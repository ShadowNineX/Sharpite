//! Forwards OLE drag phases to a visual WebView2 controller on the owning STA.
use super::{composition, detach_controller, Window};
use std::cell::{Cell, RefCell};
use std::rc::{Rc, Weak};
use webview2_com::Microsoft::Web::WebView2::Win32::{
    ICoreWebView2CompositionController3, ICoreWebView2Controller, ICoreWebView2Controller4,
};
use windows::core::{implement, IUnknownImpl, Interface, Ref, Result};
use windows::Win32::Foundation::{E_UNEXPECTED, HWND, POINT, POINTL, RECT};
use windows::Win32::Graphics::Gdi::{
    CreateRectRgn, DeleteObject, GetWindowRgn, PtInRegion, ScreenToClient, RGN_ERROR,
};
use windows::Win32::System::Com::IDataObject;
use windows::Win32::System::Ole::{
    IDropTarget, IDropTarget_Impl, RegisterDragDrop, RevokeDragDrop, DROPEFFECT,
};
use windows::Win32::System::SystemServices::MODIFIERKEYS_FLAGS;
use windows::Win32::UI::WindowsAndMessaging::{
    GetClientRect, GetWindowRect, IsChild, IsWindowVisible, WindowFromPoint,
};

pub(super) struct Registration {
    route: Rc<Route>,
    _target: IDropTarget,
    hwnd: HWND,
}

impl Drop for Registration {
    fn drop(&mut self) {
        unsafe { self.route.revoke(self.hwnd) };
    }
}

pub(super) unsafe fn enable(w: &Rc<Window>, base: &ICoreWebView2Controller) -> Result<()> {
    if w.composition_drop.borrow().is_some() {
        return Ok(());
    }
    if w.composition_drop_busy.replace(true) {
        return Err(E_UNEXPECTED.into());
    }
    let _operation = composition::Operation::begin();
    let result = (|| {
        let controller = base.cast::<ICoreWebView2CompositionController3>()?;
        base.cast::<ICoreWebView2Controller4>()?
            .SetAllowExternalDrop(true)?;
        let route = Rc::new(Route {
            window: Rc::downgrade(w),
            controller,
            registered: Cell::new(false),
            revision: Cell::new(0),
            drag: RefCell::new(None),
        });
        if !w.active() || w.browser_file_drop.borrow().is_none() {
            return Err(E_UNEXPECTED.into());
        }
        let target: IDropTarget = Target(route.clone()).into();
        RegisterDragDrop(w.hwnd, &target)?;
        route.registered.set(true);
        let registration = Registration {
            route,
            _target: target,
            hwnd: w.hwnd,
        };
        if !w.active() || w.browser_file_drop.borrow().is_none() {
            return Err(E_UNEXPECTED.into());
        }
        w.composition_drop.replace(Some(registration));
        Ok(())
    })();
    finish(w);
    result
}

pub(super) unsafe fn cancel(w: &Window) {
    let route = w
        .composition_drop
        .borrow()
        .as_ref()
        .map(|registration| registration.route.clone());
    if let Some(route) = route {
        route.cancel();
    }
}

pub(super) unsafe fn revoke(w: &Window) {
    let route = w
        .composition_drop
        .borrow()
        .as_ref()
        .map(|registration| registration.route.clone());
    if let Some(route) = route {
        route.revoke(w.hwnd);
    }
}

unsafe fn finish(w: &Window) {
    w.composition_drop_busy.set(false);
    if w.composition_drop_detach.replace(false) {
        detach_controller(w);
    } else if w.browser_file_drop.borrow().is_none() {
        drop(w.composition_drop.take());
    }
}

struct Drag {
    data: IDataObject,
    entered: bool,
}

struct Route {
    window: Weak<Window>,
    controller: ICoreWebView2CompositionController3,
    registered: Cell<bool>,
    revision: Cell<u64>,
    drag: RefCell<Option<Drag>>,
}

impl Route {
    fn current(&self, w: &Window, revision: u64) -> bool {
        self.revision.get() == revision
            && self.registered.get()
            && !w.composition_drop_detach.get()
            && w.active()
            && w.browser_file_drop.borrow().is_some()
    }

    unsafe fn leave(&self, drag: &mut Option<Drag>) {
        if let Some(drag) = drag {
            if std::mem::take(&mut drag.entered) {
                let _ = self.controller.DragLeave();
            }
        }
    }

    unsafe fn cancel(&self) {
        self.revision.set(self.revision.get().wrapping_add(1));
        // The in-flight call owns the drag while COM can pump and will observe the changed revision.
        let Some(mut drag) = self.drag.take() else {
            return;
        };
        if let Some(w) = self.window.upgrade() {
            if !w.composition_drop_busy.replace(true) {
                let _operation = composition::Operation::begin();
                if std::mem::take(&mut drag.entered) {
                    let _ = self.controller.DragLeave();
                }
                drop(drag);
                finish(&w);
            }
        }
    }

    unsafe fn revoke(&self, hwnd: HWND) {
        // Revoke while WM_DESTROY still owns this HWND. The COM callback holds
        // its own counted reference even when OLE releases its registration.
        if self.registered.replace(false) {
            let _ = RevokeDragDrop(hwnd);
        }
        self.cancel();
    }

    unsafe fn dispatch(
        &self,
        effect: *mut DROPEFFECT,
        call: impl FnOnce(&Window, u64, &mut Option<Drag>, &mut u32) -> Result<()>,
    ) -> Result<()> {
        if effect.is_null() {
            self.cancel();
            return Ok(());
        }
        let mut allowed = (*effect).0;
        *effect = DROPEFFECT(0);
        let Some(w) = self.window.upgrade() else {
            return Ok(());
        };
        let revision = self.revision.get();
        if !self.current(&w, revision) {
            return Ok(());
        }
        if w.composition_drop_busy.replace(true) {
            self.cancel();
            return Ok(());
        }
        let _operation = composition::Operation::begin();
        let mut drag = self.drag.take();
        let result = call(&w, revision, &mut drag, &mut allowed);
        if self.current(&w, revision) && result.is_ok() {
            self.drag.replace(drag);
            *effect = DROPEFFECT(allowed);
        } else {
            self.leave(&mut drag);
            drop(drag);
        }
        finish(&w);
        result
    }
}

// Drag coordinates are screen pixels. Check the actual HWND region, so replacement,
// resize and native hit-test holes use the same shape that Win32 installed.
unsafe fn client_point(hwnd: HWND, screen: POINTL) -> Option<POINT> {
    if !IsWindowVisible(hwnd).as_bool() {
        return None;
    }
    let target = WindowFromPoint(POINT {
        x: screen.x,
        y: screen.y,
    });
    if target != hwnd && !IsChild(hwnd, target).as_bool() {
        return None;
    }
    let mut client = POINT {
        x: screen.x,
        y: screen.y,
    };
    let (mut client_bounds, mut window_bounds) = (RECT::default(), RECT::default());
    if !ScreenToClient(hwnd, &mut client).as_bool()
        || GetClientRect(hwnd, &mut client_bounds).is_err()
        || GetWindowRect(hwnd, &mut window_bounds).is_err()
        || client.x < client_bounds.left
        || client.y < client_bounds.top
        || client.x >= client_bounds.right
        || client.y >= client_bounds.bottom
    {
        return None;
    }
    let region = CreateRectRgn(0, 0, 0, 0);
    if region.is_invalid() {
        return None;
    }
    // An ordinary rectangular HWND has no region. WindowFromPoint already
    // proved ownership in either case, including when a peer covers the point.
    let hit = GetWindowRgn(hwnd, region) == RGN_ERROR
        || PtInRegion(
            region,
            screen.x - window_bounds.left,
            screen.y - window_bounds.top,
        )
        .as_bool();
    let _ = DeleteObject(region.into());
    hit.then_some(client)
}

#[implement(IDropTarget)]
struct Target(Rc<Route>);

impl IDropTarget_Impl for Target_Impl {
    fn DragEnter(
        &self,
        data: Ref<IDataObject>,
        keys: MODIFIERKEYS_FLAGS,
        point: &POINTL,
        effect: *mut DROPEFFECT,
    ) -> Result<()> {
        let _keepalive: IDropTarget = self.to_interface();
        unsafe {
            self.0.dispatch(effect, |w, revision, drag, allowed| {
                self.0.leave(drag);
                *drag = data.as_ref().map(|data| Drag {
                    data: data.clone(),
                    entered: false,
                });
                let Some((point, drag)) = client_point(w.hwnd, *point).zip(drag.as_mut()) else {
                    *allowed = 0;
                    return Ok(());
                };
                if !self.0.current(w, revision) {
                    *allowed = 0;
                    return Ok(());
                }
                drag.entered = true;
                self.0
                    .controller
                    .DragEnter(&drag.data, keys.0, point, allowed)?;
                Ok(())
            })
        }
    }

    fn DragOver(
        &self,
        keys: MODIFIERKEYS_FLAGS,
        point: &POINTL,
        effect: *mut DROPEFFECT,
    ) -> Result<()> {
        let _keepalive: IDropTarget = self.to_interface();
        unsafe {
            self.0.dispatch(effect, |w, revision, drag, allowed| {
                let Some(point) = client_point(w.hwnd, *point) else {
                    self.0.leave(drag);
                    *allowed = 0;
                    return Ok(());
                };
                let Some(drag) = drag.as_mut() else {
                    *allowed = 0;
                    return Ok(());
                };
                if !self.0.current(w, revision) {
                    *allowed = 0;
                    return Ok(());
                }
                if !drag.entered {
                    let mut entered = *allowed;
                    drag.entered = true;
                    self.0
                        .controller
                        .DragEnter(&drag.data, keys.0, point, &mut entered)?;
                }
                if self.0.current(w, revision) {
                    self.0.controller.DragOver(keys.0, point, allowed)?;
                }
                Ok(())
            })
        }
    }

    fn DragLeave(&self) -> Result<()> {
        let _keepalive: IDropTarget = self.to_interface();
        unsafe { self.0.cancel() };
        Ok(())
    }

    fn Drop(
        &self,
        data: Ref<IDataObject>,
        keys: MODIFIERKEYS_FLAGS,
        point: &POINTL,
        effect: *mut DROPEFFECT,
    ) -> Result<()> {
        let _keepalive: IDropTarget = self.to_interface();
        unsafe {
            self.0.dispatch(effect, |w, revision, drag, allowed| {
                let Some(point) = client_point(w.hwnd, *point) else {
                    self.0.leave(drag);
                    *drag = None;
                    *allowed = 0;
                    return Ok(());
                };
                if !self.0.current(w, revision) {
                    *allowed = 0;
                    return Ok(());
                }
                let Some(_active) = drag.take().filter(|drag| drag.entered) else {
                    *allowed = 0;
                    return Ok(());
                };
                let Some(data) = data.as_ref() else {
                    let _ = self.0.controller.DragLeave();
                    *allowed = 0;
                    return Ok(());
                };
                let result = self.0.controller.Drop(data, keys.0, point, allowed);
                if result.is_err() {
                    let _ = self.0.controller.DragLeave();
                }
                result
            })
        }
    }
}
