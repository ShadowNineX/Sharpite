//! Opt-in placement of AppKit factory buttons in a Sharpite-owned content view.
use super::{entry, is_initialized, is_quitting, native, MainThreadMarker, WindowEntry};
use block2::RcBlock;
use objc2::{rc::Retained, runtime::ProtocolObject};
use objc2_app_kit::{
    NSAccessibility, NSAutoresizingMaskOptions, NSButton, NSView, NSWindow, NSWindowButton,
    NSWindowDidEndSheetNotification, NSWindowDidResizeNotification, NSWindowDidUpdateNotification,
    NSWindowStyleMask, NSWindowTitleVisibility, NSWindowWillBeginSheetNotification,
    NSWindowWillEnterFullScreenNotification, NSWindowWillExitFullScreenNotification,
};
use objc2_foundation::{NSNotification, NSNotificationCenter, NSObjectProtocol, NSPoint, NSRect};
use std::{
    cell::RefCell,
    collections::{hash_map::Entry, HashMap},
    ptr::{self, NonNull},
};

const KINDS: [NSWindowButton; 3] = [
    NSWindowButton::CloseButton,
    NSWindowButton::MiniaturizeButton,
    NSWindowButton::ZoomButton,
];

thread_local! {
    static PREPARED: RefCell<HashMap<i32, NSPoint>> = RefCell::new(HashMap::new());
}

#[derive(Default)]
pub(super) struct State {
    request: Option<NSPoint>,
    overlay: Option<Overlay>,
    observers: Vec<Retained<ProtocolObject<dyn NSObjectProtocol>>>,
}

impl Drop for State {
    fn drop(&mut self) {
        self.unobserve();
    }
}

impl State {
    fn unobserve(&mut self) {
        if self.observers.is_empty() {
            return;
        }
        let center = NSNotificationCenter::defaultCenter();
        for observer in self.observers.drain(..) {
            unsafe { center.removeObserver((*observer).as_ref()) };
        }
    }

    unsafe fn observe(&mut self, w: &WindowEntry, window: &NSWindow) {
        if !self.observers.is_empty() {
            return;
        }
        let id = w.id;
        let center = NSNotificationCenter::defaultCenter();
        for (name, suspend) in [
            (NSWindowDidUpdateNotification, false),
            (NSWindowDidResizeNotification, false),
            (NSWindowDidEndSheetNotification, false),
            (NSWindowWillBeginSheetNotification, true),
            (NSWindowWillEnterFullScreenNotification, true),
            (NSWindowWillExitFullScreenNotification, true),
        ] {
            // These are notifications scoped to this AppKit window. The handler
            // resolves its current live owner and holds no Objective-C object.
            let update = RcBlock::new(move |_: NonNull<NSNotification>| {
                if MainThreadMarker::new().is_some() && !is_quitting() {
                    if let Some(w) = entry(id) {
                        if let Ok(mut state) = w.title_bar.traffic_lights.try_borrow_mut() {
                            if suspend {
                                if let Some(overlay) = &state.overlay {
                                    overlay.suspend();
                                }
                            } else {
                                state.reconcile(&w);
                            }
                        }
                    }
                }
            });
            self.observers
                .push(center.addObserverForName_object_queue_usingBlock(
                    Some(name),
                    Some(window),
                    None,
                    &update,
                ));
        }
    }

    fn remove(&mut self, window: &NSWindow) {
        if let Some(overlay) = self.overlay.take() {
            overlay.unmount(window);
        }
    }

    unsafe fn reconcile(&mut self, w: &WindowEntry) -> bool {
        let window = native(w);
        if transitioning(w, window) {
            // Avoid replacing the web content view during AppKit's transition.
            if let Some(overlay) = &self.overlay {
                overlay.suspend();
            }
            return false;
        }
        if self
            .request
            .is_some_and(|point| self.layout(w, window, point))
        {
            return true;
        }
        self.remove(window);
        if self.request.is_none() {
            self.unobserve();
        }
        false
    }

    fn layout(&mut self, w: &WindowEntry, window: &NSWindow, point: NSPoint) -> bool {
        if !eligible(w, window) {
            return false;
        }
        if let Some(overlay) = &self.overlay {
            if overlay.owns_content(window) && overlay.has_installed_buttons(window) {
                return overlay.place(window, point);
            }
            self.remove(window);
        }
        let Some(mtm) = MainThreadMarker::new() else {
            return false;
        };
        self.overlay = Overlay::mount(w, window, point, mtm);
        self.overlay.is_some()
    }
}

pub(super) unsafe fn reconcile(w: &WindowEntry) {
    if let Ok(mut state) = w.title_bar.traffic_lights.try_borrow_mut() {
        if state.request.is_some() || state.overlay.is_some() {
            state.reconcile(w);
        }
    }
}

fn eligible(w: &WindowEntry, window: &NSWindow) -> bool {
    let style = window.styleMask();
    w.decorated.get()
        && !w.notch
        && !transitioning(w, window)
        && w.backdrop.get().is_null()
        && style.contains(NSWindowStyleMask::Titled | NSWindowStyleMask::FullSizeContentView)
        && window.titlebarAppearsTransparent()
        && window.titleVisibility() == NSWindowTitleVisibility::Hidden
        && window.toolbar().is_none()
        && window.tabbedWindows().is_none_or(|tabs| tabs.count() <= 1)
}

fn transitioning(w: &WindowEntry, window: &NSWindow) -> bool {
    w.fullscreen_transition.get()
        || w.simple_fullscreen.active()
        || w.simple_fullscreen.changing()
        || window.styleMask().contains(NSWindowStyleMask::FullScreen)
        || window.attachedSheet().is_some()
}

struct Overlay {
    web: Retained<NSView>,
    previous_mask: NSAutoresizingMaskOptions,
    container: Retained<NSView>,
    originals: Vec<Retained<NSButton>>,
    controls: Vec<Retained<NSButton>>,
    horizontal_offsets: [f64; 3],
}

impl Overlay {
    fn mount(
        w: &WindowEntry,
        window: &NSWindow,
        point: NSPoint,
        mtm: MainThreadMarker,
    ) -> Option<Self> {
        let web = window
            .contentView()
            .filter(|view| ptr::from_ref(&**view).cast() == w.view.cast_const())?;
        let originals: Vec<_> = KINDS
            .iter()
            .map(|&kind| {
                window
                    .standardWindowButton(kind)
                    .filter(|button| !button.isHiddenOrHasHiddenAncestor())
            })
            .collect::<Option<_>>()?;
        let controls: Vec<_> = KINDS
            .iter()
            .map(|&kind| {
                NSWindow::standardWindowButton_forStyleMask(kind, window.styleMask(), mtm)
                    .filter(|button| button.action().is_some())
            })
            .collect::<Option<_>>()?;
        let container = NSView::initWithFrame(mtm.alloc(), web.frame());
        let previous_mask = web.autoresizingMask();
        let installed_x =
            |button: &NSButton| button.convertRect_toView(button.bounds(), None).origin.x;
        let first = installed_x(&originals[0]);
        let horizontal_offsets =
            std::array::from_fn(|index| installed_x(&originals[index]) - first);
        let overlay = Self {
            web,
            previous_mask,
            container,
            originals,
            controls,
            horizontal_offsets,
        };
        overlay.frames(window, point)?;

        let responder = window.firstResponder();
        window.setContentView(Some(&overlay.container));
        overlay.web.setAutoresizingMask(
            NSAutoresizingMaskOptions::ViewWidthSizable
                | NSAutoresizingMaskOptions::ViewHeightSizable,
        );
        overlay.web.setFrame(overlay.container.bounds());
        overlay.container.addSubview(&overlay.web);
        for (button, original) in overlay.controls.iter().zip(&overlay.originals) {
            // AppKit sets the action on factory buttons. Only set their target.
            unsafe { button.setTarget(Some(window)) };
            if NSAccessibility::accessibilityLabel(&**button).is_none() {
                if let Some(label) = NSAccessibility::accessibilityLabel(&**original) {
                    NSAccessibility::setAccessibilityLabel(&**button, Some(&label));
                }
            }
            overlay.container.addSubview(button);
        }
        if responder.is_some() {
            window.makeFirstResponder(responder.as_deref());
        }
        if !overlay.place(window, point) {
            overlay.unmount(window);
            return None;
        }
        Some(overlay)
    }

    fn owns_content(&self, window: &NSWindow) -> bool {
        window
            .contentView()
            .is_some_and(|view| ptr::eq(&*view, &*self.container))
            && self.container.subviews().containsObject(&self.web)
    }

    fn has_installed_buttons(&self, window: &NSWindow) -> bool {
        KINDS.iter().zip(&self.originals).all(|(&kind, original)| {
            window
                .standardWindowButton(kind)
                .is_some_and(|button| ptr::eq(&*button, &**original))
        })
    }

    fn frames(&self, window: &NSWindow, point: NSPoint) -> Option<Vec<NSRect>> {
        let frame = window.frame();
        let origin = window.convertPointFromScreen(NSPoint::new(
            frame.origin.x + point.x,
            frame.origin.y + frame.size.height - point.y,
        ));
        let safe = window.contentLayoutRect();
        let frames: Vec<_> = self
            .controls
            .iter()
            .zip(self.horizontal_offsets)
            .map(|(button, offset)| {
                let size = button.frame().size;
                let x = origin.x + offset;
                let y = origin.y - size.height;
                // Keep AppKit's reserved title/toolbar region clear. Frames in the
                // content region can receive pointer and keyboard input normally.
                (size.width > 0.0
                    && size.height > 0.0
                    && offset >= 0.0
                    && x >= safe.origin.x
                    && y >= safe.origin.y
                    && x + size.width <= safe.origin.x + safe.size.width
                    && y + size.height <= safe.origin.y + safe.size.height)
                    .then(|| NSRect::new(NSPoint::new(x, y), size))
            })
            .collect::<Option<_>>()?;
        frames
            .windows(2)
            .all(|pair| pair[0].origin.x + pair[0].size.width <= pair[1].origin.x)
            .then_some(frames)
    }

    fn place(&self, window: &NSWindow, point: NSPoint) -> bool {
        let Some(frames) = self.frames(window, point) else {
            return false;
        };
        for ((control, original), frame) in self.controls.iter().zip(&self.originals).zip(frames) {
            let local = self.container.convertRect_fromView(frame, None);
            if control.frame() != local {
                control.setFrame(local);
            }
            if control.isEnabled() != original.isEnabled() {
                control.setEnabled(original.isEnabled());
            }
            let measured = control.convertRect_toView(control.bounds(), None);
            if (measured.origin.x - frame.origin.x).abs() > 0.01
                || (measured.origin.y - frame.origin.y).abs() > 0.01
            {
                return false;
            }
        }
        for control in &self.controls {
            if control.isHidden() {
                control.setHidden(false);
            }
        }
        for original in &self.originals {
            if !original.isHidden() {
                original.setHidden(true);
            }
        }
        true
    }

    fn suspend(&self) {
        for control in &self.controls {
            if !control.isHidden() {
                control.setHidden(true);
            }
        }
        for original in &self.originals {
            if original.isHidden() {
                original.setHidden(false);
            }
        }
    }

    fn unmount(self, window: &NSWindow) {
        self.suspend();
        if self.owns_content(window) {
            let responder = window.firstResponder().filter(|responder| {
                self.controls.iter().all(|button| {
                    ptr::from_ref(&**button).cast::<()>()
                        != ptr::from_ref(&**responder).cast::<()>()
                })
            });
            self.web.removeFromSuperview();
            self.web.setAutoresizingMask(self.previous_mask);
            window.setContentView(Some(&self.web));
            if responder.is_some() {
                window.makeFirstResponder(responder.as_deref());
            }
        }
    }
}

fn coordinates(x: f64, y: f64) -> Option<NSPoint> {
    (x.is_finite() && y.is_finite() && x >= 0.0 && y >= 0.0).then(|| NSPoint::new(x, y))
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_traffic_lights_prepare(id: i32, x: f64, y: f64) -> i32 {
    if MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || id <= 0
        || entry(id).is_some()
    {
        return 0;
    }
    let Some(point) = coordinates(x, y) else {
        return 0;
    };
    PREPARED.with_borrow_mut(|pending| match pending.entry(id) {
        Entry::Vacant(slot) => {
            slot.insert(point);
            1
        }
        Entry::Occupied(_) => 0,
    })
}

#[no_mangle]
pub extern "C" fn sp_mac_traffic_lights_cancel(id: i32) {
    PREPARED.with_borrow_mut(|pending| pending.remove(&id));
}

pub(in crate::macos) unsafe fn apply_prepared_traffic_lights(w: &WindowEntry) -> i32 {
    let Some(point) = PREPARED.with_borrow_mut(|pending| pending.remove(&w.id)) else {
        return 1;
    };
    let window = native(w);
    w.title_bar
        .traffic_lights
        .borrow_mut()
        .apply(w, window, point)
}

impl State {
    unsafe fn apply(&mut self, w: &WindowEntry, window: &NSWindow, point: NSPoint) -> i32 {
        if !self.layout(w, window, point) {
            self.reconcile(w);
            return 0;
        }
        self.request = Some(point);
        self.observe(w, window);
        2
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_traffic_lights(id: i32, mode: i32, x: f64, y: f64) -> i32 {
    if MainThreadMarker::new().is_none() || is_quitting() {
        return 0;
    }
    let Some(w) = entry(id).filter(|w| !w.notch) else {
        return 0;
    };
    let window = native(&w);
    let Ok(mut state) = w.title_bar.traffic_lights.try_borrow_mut() else {
        return 0;
    };
    match mode {
        -1 => {
            if state.reconcile(&w) {
                2
            } else {
                1
            }
        }
        0 => {
            state.request = None;
            state.reconcile(&w);
            1
        }
        1 => coordinates(x, y).map_or(0, |point| state.apply(&w, window, point)),
        _ => 0,
    }
}

#[cfg(feature = "native-probes")]
pub(in crate::macos) unsafe fn traffic_lights_probe() {
    use crate::{
        abi::SP_DECORATIONS,
        macos::{simple_fullscreen, webview, window},
    };
    use objc2_app_kit::{NSScreen, NSToolbar, NSWindowOrderingMode};
    use objc2_foundation::{NSSize, NSString};

    let mtm = MainThreadMarker::new().expect("AppKit UI thread");
    if NSScreen::screens(mtm).count() == 0 {
        println!("SKIP: AppKit factory button probe requires a display");
        return;
    }
    const ID: i32 = 758;
    const PEER: i32 = 759;
    let create = |id| {
        assert_eq!(
            webview::sp_create_window(
                id,
                c"Native traffic-light layout fixture".as_ptr(),
                500,
                300,
                c"about:blank".as_ptr(),
                ptr::null(),
                0,
                0,
                c"".as_ptr(),
                0,
            ),
            1
        );
    };
    assert_eq!(super::sp_mac_title_bar_prepare(ID, 2, 1, -1), 1);
    create(ID);
    create(PEER);
    let w = entry(ID).expect("owned traffic-light fixture window");
    let peer = entry(PEER).expect("owned peer fixture window");
    let native_window = native(&w);
    let peer_window = native(&peer);
    let frame = native_window.frame();
    let safe = native_window.convertRectToScreen(native_window.contentLayoutRect());
    let x = safe.origin.x - frame.origin.x + 45.0;
    let y = frame.origin.y + frame.size.height - safe.origin.y - safe.size.height + 16.0;
    let original = native_window
        .standardWindowButton(KINDS[0])
        .expect("original Close");
    let peer_close = peer_window
        .standardWindowButton(KINDS[0])
        .expect("peer Close");
    assert!(!original.isHidden() && !peer_close.isHidden());
    assert_eq!(sp_mac_traffic_lights(PEER, 1, x, y), 0);
    assert_eq!(sp_mac_traffic_lights(ID, 1, x, y), 2);
    assert_eq!(native_window.frame(), frame);
    assert!(original.isHidden() && !peer_close.isHidden());
    assert_eq!(sp_mac_traffic_lights(ID, 1, f64::NAN, y), 0);
    assert_eq!(sp_mac_traffic_lights(ID, 1, x + frame.size.width, y), 0);

    let close_at = |x: f64, y: f64| {
        let state = w.title_bar.traffic_lights.borrow();
        let overlay = state.overlay.as_ref().expect("installed factory controls");
        let close = overlay.controls[0].clone();
        assert!(!ptr::eq(&*close, &*original));
        let position =
            native_window.convertRectToScreen(close.convertRect_toView(close.bounds(), None));
        let frame = native_window.frame();
        assert!((position.origin.x - frame.origin.x - x).abs() <= 0.01);
        assert!(
            (frame.origin.y + frame.size.height - position.origin.y - position.size.height - y)
                .abs()
                <= 0.01
        );
        for button in &overlay.controls {
            assert!(button
                .target()
                .is_some_and(|target| ptr::from_ref(&*target) == w.window.cast_const()));
            assert!(button.action().is_some());
            assert!(NSAccessibility::accessibilityRole(&**button).is_some());
            let rect = button.frame();
            let center = NSPoint::new(
                rect.origin.x + rect.size.width / 2.0,
                rect.origin.y + rect.size.height / 2.0,
            );
            assert!(button.hitTest(center).is_some());
        }
        close
    };
    close_at(x, y);
    assert_eq!(sp_mac_traffic_lights(ID, 1, x + 24.0, y + 6.0), 2);
    close_at(x + 24.0, y + 6.0);
    native_window.setContentSize(NSSize::new(530.0, 320.0));
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 2);
    close_at(x + 24.0, y + 6.0);

    let before_fullscreen = native_window.contentView().unwrap();
    assert_eq!(simple_fullscreen::sp_window_simple_fullscreen(ID, 1), 1);
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 1);
    assert!(native_window
        .contentView()
        .is_some_and(|view| ptr::eq(&*view, &*before_fullscreen)));
    assert_eq!(simple_fullscreen::sp_window_simple_fullscreen(ID, 0), 1);
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 2);
    close_at(x + 24.0, y + 6.0);

    assert_eq!(window::sp_control(ID, SP_DECORATIONS, 0, 0, ptr::null()), 1);
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 1);
    assert!(!original.isHidden());
    assert_eq!(window::sp_control(ID, SP_DECORATIONS, 1, 0, ptr::null()), 1);
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 2);

    let toolbar = NSToolbar::initWithIdentifier(
        mtm.alloc(),
        &NSString::from_str("org.sharpite.traffic-lights-fixture"),
    );
    native_window.setToolbar(Some(&toolbar));
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 1);
    assert!(!native_window
        .standardWindowButton(KINDS[0])
        .unwrap()
        .isHidden());
    native_window.setToolbar(None);
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 2);

    let tab_id = NSString::from_str("org.sharpite.traffic-lights-fixture");
    native_window.setTabbingIdentifier(&tab_id);
    peer_window.setTabbingIdentifier(&tab_id);
    native_window.addTabbedWindow_ordered(peer_window, NSWindowOrderingMode::Above);
    assert!(native_window
        .tabbedWindows()
        .is_some_and(|tabs| tabs.count() == 2));
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 1);
    native_window.tabGroup().unwrap().removeWindow(peer_window);
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 2);

    assert_eq!(sp_mac_traffic_lights(ID, 0, 0.0, 0.0), 1);
    assert!(!native_window
        .standardWindowButton(KINDS[0])
        .unwrap()
        .isHidden());
    assert!(native_window
        .contentView()
        .is_some_and(|view| ptr::from_ref(&*view).cast() == w.view.cast_const()));

    assert_eq!(sp_mac_traffic_lights(ID, 1, x, y), 2);
    close_at(x, y).performClick(None);
    assert!(entry(ID).is_none());
    assert!(entry(PEER).is_some());

    assert_eq!(sp_mac_traffic_lights_prepare(ID, x, y), 1);
    assert_eq!(sp_mac_traffic_lights_prepare(ID, x + 1.0, y), 0);
    sp_mac_traffic_lights_cancel(ID);
    assert_eq!(sp_mac_traffic_lights_prepare(ID, x, y), 1);
    assert_eq!(super::sp_mac_title_bar_prepare(ID, 2, 1, -1), 1);
    create(ID);
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 2);
    webview::sp_close(ID);
    assert_eq!(super::sp_mac_title_bar_prepare(ID, 2, 1, -1), 1);
    create(ID);
    assert_eq!(sp_mac_traffic_lights(ID, -1, 0.0, 0.0), 1);
    webview::sp_close(ID);
    webview::sp_close(PEER);
    println!("PASS: AppKit factory traffic-light coordinates, startup, restoration, peer isolation and native Close action");
}
