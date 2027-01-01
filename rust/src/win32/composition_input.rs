use super::*;
use windows::Win32::Graphics::Gdi::ScreenToClient;
use windows::Win32::UI::Accessibility::{
    IRawElementProviderSimple, UiaReturnRawElementProvider, UiaRootObjectId,
};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    GetCapture, GetFocus, ReleaseCapture, SetCapture, SetFocus, TrackMouseEvent, TME_CANCEL,
    TME_LEAVE, TRACKMOUSEEVENT, TRACKMOUSEEVENT_FLAGS,
};
use windows::Win32::UI::Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass};
use windows::Win32::UI::WindowsAndMessaging::*;

const MOUSE_BUTTON_KEYS: usize = 0x0073;
const MOUSE_LEAVE_MESSAGE: u32 = COREWEBVIEW2_MOUSE_EVENT_KIND_LEAVE.0 as u32;

pub(super) struct Route {
    id: i32,
    hwnd: HWND,
    controller: ICoreWebView2CompositionController,
    base: ICoreWebView2Controller,
    cursor_changed: i64,
    attached: Cell<bool>,
    captured: Cell<bool>,
    tracking: Cell<bool>,
    automation_exposed: Cell<bool>,
}

impl Route {
    pub(super) unsafe fn install(
        id: i32,
        hwnd: HWND,
        controller: &ICoreWebView2CompositionController,
        base: &ICoreWebView2Controller,
    ) -> Result<Rc<Self>> {
        base.SetIsVisible(IsWindowVisible(hwnd).as_bool())?;
        let changed = wv::CursorChangedEventHandler::create(Box::new(move |_, _| {
            let mut point = POINT::default();
            if GetCursorPos(&mut point).is_ok() && WindowFromPoint(point) == hwnd {
                SendMessageW(
                    hwnd,
                    WM_SETCURSOR,
                    Some(WPARAM(hwnd.0 as usize)),
                    Some(LPARAM(((WM_MOUSEMOVE << 16) | HTCLIENT) as isize)),
                );
            }
            Ok(())
        }));
        let mut cursor_changed = 0;
        controller.add_CursorChanged(&changed, &mut cursor_changed)?;
        if !SetWindowSubclass(hwnd, Some(subclass), id as usize, 0).as_bool() {
            let _ = controller.remove_CursorChanged(cursor_changed);
            return Err(E_FAIL.into());
        }
        Ok(Rc::new(Self {
            id,
            hwnd,
            controller: controller.clone(),
            base: base.clone(),
            cursor_changed,
            attached: Cell::new(true),
            captured: Cell::new(false),
            tracking: Cell::new(false),
            automation_exposed: Cell::new(false),
        }))
    }

    pub(super) unsafe fn detach(&self) {
        if !self.attached.replace(false) {
            return;
        }
        let _ = RemoveWindowSubclass(self.hwnd, Some(subclass), self.id as usize);
        self.cancel_mouse();
        let _ = self.controller.remove_CursorChanged(self.cursor_changed);
        if self.automation_exposed.get() {
            UiaReturnRawElementProvider(
                self.hwnd,
                WPARAM(0),
                LPARAM(0),
                None::<&IRawElementProviderSimple>,
            );
        }
    }

    pub(super) unsafe fn set_cursor(&self) -> bool {
        let mut cursor = HCURSOR::default();
        if self.controller.Cursor(&mut cursor).is_err() {
            return false;
        }
        SetCursor((!cursor.is_invalid()).then_some(cursor));
        true
    }

    pub(super) unsafe fn focus_if_current(&self) {
        if GetFocus() == self.hwnd {
            let _ = self
                .base
                .MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
        }
    }

    unsafe fn handle(&self, message: u32, wparam: WPARAM, lparam: LPARAM) -> Option<LRESULT> {
        match message {
            WM_SETFOCUS => self.focus_if_current(),
            WM_SHOWWINDOW => {
                let visible = wparam.0 != 0;
                if !visible {
                    self.cancel_mouse();
                    if let Some(w) = window(self.id) {
                        composition_drop::cancel(&w);
                    }
                }
                let _ = self.base.SetIsVisible(visible);
            }
            WM_CANCELMODE => {
                self.cancel_mouse();
                if let Some(w) = window(self.id) {
                    composition_drop::cancel(&w);
                }
            }
            WM_CAPTURECHANGED => {
                if self.captured.replace(false) {
                    self.leave();
                    if let Some(w) = window(self.id) {
                        composition_drop::cancel(&w);
                    }
                }
            }
            WM_NCDESTROY => self.detach(),
            WM_GETOBJECT if lparam.0 as i32 == UiaRootObjectId => {
                let provider = self
                    .controller
                    .cast::<ICoreWebView2CompositionController2>()
                    .and_then(|controller| controller.AutomationProvider())
                    .and_then(|provider| provider.cast::<IRawElementProviderSimple>())
                    .ok()?;
                self.automation_exposed.set(true);
                return Some(UiaReturnRawElementProvider(
                    self.hwnd, wparam, lparam, &provider,
                ));
            }
            MOUSE_LEAVE_MESSAGE => {
                self.tracking.set(false);
                self.leave();
                return Some(LRESULT(0));
            }
            WM_MOUSEMOVE | WM_MOUSEWHEEL | WM_MOUSEHWHEEL | WM_LBUTTONDOWN | WM_LBUTTONUP
            | WM_LBUTTONDBLCLK | WM_RBUTTONDOWN | WM_RBUTTONUP | WM_RBUTTONDBLCLK
            | WM_MBUTTONDOWN | WM_MBUTTONUP | WM_MBUTTONDBLCLK | WM_XBUTTONDOWN | WM_XBUTTONUP
            | WM_XBUTTONDBLCLK => {
                return self.mouse(message, wparam, lparam);
            }
            _ => {}
        }
        None
    }

    unsafe fn mouse(&self, message: u32, wparam: WPARAM, lparam: LPARAM) -> Option<LRESULT> {
        let mut point = mouse_point(lparam);
        if matches!(message, WM_MOUSEWHEEL | WM_MOUSEHWHEEL) {
            // Windows can route a wheel message to the focused HWND while the
            // pointer is over a transparent hole or another window.
            if !self.captured.get() || GetCapture() != self.hwnd {
                let hit = WindowFromPoint(point);
                if hit != self.hwnd && !IsChild(self.hwnd, hit).as_bool() {
                    return None;
                }
            }
            if !ScreenToClient(self.hwnd, &mut point).as_bool() {
                return None;
            }
        }
        if message == WM_MOUSEMOVE && !self.tracking.get() {
            self.tracking.set(self.track(TME_LEAVE));
        }
        if matches!(
            message,
            WM_LBUTTONDOWN
                | WM_LBUTTONDBLCLK
                | WM_RBUTTONDOWN
                | WM_RBUTTONDBLCLK
                | WM_MBUTTONDOWN
                | WM_MBUTTONDBLCLK
                | WM_XBUTTONDOWN
                | WM_XBUTTONDBLCLK
        ) {
            let focused = GetFocus();
            if focused != self.hwnd
                && !IsChild(self.hwnd, focused).as_bool()
                && GetForegroundWindow() == self.hwnd
            {
                let _ = SetFocus(Some(self.hwnd));
            }
            if GetCapture().is_invalid() {
                SetCapture(self.hwnd);
                self.captured.set(GetCapture() == self.hwnd);
            }
        }
        // Sharpite's UI thread is per-monitor aware. Win32 client points and
        // WebView2's default raw-pixel bounds use the same physical coordinates.
        let result = self.controller.SendMouseInput(
            COREWEBVIEW2_MOUSE_EVENT_KIND(message as i32),
            COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS((wparam.0 & 0xFFFF) as i32),
            mouse_data(message, wparam),
            point,
        );
        if matches!(
            message,
            WM_LBUTTONUP | WM_RBUTTONUP | WM_MBUTTONUP | WM_XBUTTONUP
        ) && wparam.0 & MOUSE_BUTTON_KEYS == 0
        {
            self.release_capture();
        }
        result.ok().map(|()| {
            LRESULT(isize::from(matches!(
                message,
                WM_XBUTTONDOWN | WM_XBUTTONUP | WM_XBUTTONDBLCLK
            )))
        })
    }

    unsafe fn track(&self, flags: TRACKMOUSEEVENT_FLAGS) -> bool {
        TrackMouseEvent(&mut TRACKMOUSEEVENT {
            cbSize: size_of::<TRACKMOUSEEVENT>() as u32,
            dwFlags: flags,
            hwndTrack: self.hwnd,
            dwHoverTime: 0,
        })
        .is_ok()
    }

    unsafe fn leave(&self) {
        let _ = self.controller.SendMouseInput(
            COREWEBVIEW2_MOUSE_EVENT_KIND_LEAVE,
            COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_NONE,
            0,
            POINT::default(),
        );
    }

    unsafe fn cancel_mouse(&self) {
        if self.tracking.replace(false) {
            self.track(TME_CANCEL | TME_LEAVE);
            self.leave();
        }
        self.release_capture();
    }

    unsafe fn release_capture(&self) {
        if self.captured.replace(false) && GetCapture() == self.hwnd {
            let _ = ReleaseCapture();
        }
    }
}

unsafe extern "system" fn subclass(
    hwnd: HWND,
    message: u32,
    wparam: WPARAM,
    lparam: LPARAM,
    id: usize,
    _: usize,
) -> LRESULT {
    let input = window(id as i32).and_then(|window| window.composition_input.borrow().clone());
    if let Some(input) = input {
        if let Some(result) = input.handle(message, wparam, lparam) {
            return result;
        }
    }
    DefSubclassProc(hwnd, message, wparam, lparam)
}

fn mouse_point(lparam: LPARAM) -> POINT {
    POINT {
        x: lparam.0 as i16 as i32,
        y: (lparam.0 >> 16) as i16 as i32,
    }
}

fn mouse_data(message: u32, wparam: WPARAM) -> u32 {
    let high = (wparam.0 >> 16) as u16;
    match message {
        WM_MOUSEWHEEL | WM_MOUSEHWHEEL => high as i16 as i32 as u32,
        WM_XBUTTONDOWN | WM_XBUTTONUP | WM_XBUTTONDBLCLK => high as u32,
        _ => 0,
    }
}

#[test]
fn mouse_coordinates_and_wheel_deltas_keep_their_sign() {
    let point = mouse_point(LPARAM(0xfffd_fff9_u32 as isize));
    assert_eq!((point.x, point.y), (-7, -3));
    assert_eq!(mouse_data(WM_MOUSEWHEEL, WPARAM(0xff88_0004)) as i32, -120);
    assert_eq!(mouse_data(WM_MOUSEHWHEEL, WPARAM(0x0078_0008)), 120);
    assert_eq!(mouse_data(WM_XBUTTONDOWN, WPARAM(0x0002_0040)), 2);
    assert_eq!(mouse_data(WM_MOUSEMOVE, WPARAM(0xffff_0001)), 0);
}
