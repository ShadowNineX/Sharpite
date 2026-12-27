//! Native title-bar button policy for AppKit windows.
use super::{entry, is_quitting, WindowEntry};
use objc2::{
    msg_send,
    runtime::{AnyObject, Bool},
    MainThreadMarker,
};
use objc2_app_kit::{NSWindowButton, NSWindowStyleMask};
use std::ptr::null_mut;
use std::rc::Rc;

const TITLED: usize = NSWindowStyleMask::Titled.0;
const FULLSCREEN: usize = NSWindowStyleMask::FullScreen.0;
const RESIZABLE: usize = NSWindowStyleMask::Resizable.0;
const MINIMIZABLE: usize = NSWindowStyleMask::Miniaturizable.0;
const CLOSABLE: usize = NSWindowStyleMask::Closable.0;

#[derive(Clone, Copy)]
enum Button {
    Minimize = 0,
    Maximize = 1,
    Close = 2,
}

impl Button {
    fn native(self) -> NSWindowButton {
        match self {
            Self::Minimize => NSWindowButton::MiniaturizeButton,
            Self::Maximize => NSWindowButton::ZoomButton,
            Self::Close => NSWindowButton::CloseButton,
        }
    }

    fn style_flag(self) -> usize {
        match self {
            Self::Minimize => MINIMIZABLE,
            Self::Maximize => RESIZABLE,
            Self::Close => CLOSABLE,
        }
    }
}

fn titled(w: &WindowEntry, style: usize) -> bool {
    !w.notch && !w.fullscreen_transition.get() && style & (TITLED | FULLSCREEN) == TITLED
}

pub(super) fn with_preferences(w: &WindowEntry, mut style: usize) -> usize {
    if titled(w, style) {
        let preferences = w.caption_buttons.get();
        for button in [Button::Minimize, Button::Close] {
            if let Some(enabled) = preferences[button as usize] {
                let bit = button.style_flag();
                style = if enabled { style | bit } else { style & !bit };
            }
        }
    }
    style
}

unsafe fn control(w: &WindowEntry, button: Button) -> *mut AnyObject {
    let control: *mut AnyObject = msg_send![w.window, standardWindowButton: button.native()];
    if control.is_null() {
        return null_mut();
    }
    let hidden: Bool = msg_send![control, isHiddenOrHasHiddenAncestor];
    if hidden.as_bool() {
        return null_mut();
    }
    control
}

pub(super) unsafe fn apply_zoom(w: &WindowEntry) {
    // AppKit may replace the title-bar views when it changes the style mask.
    let Some(enabled) = w.caption_buttons.get()[Button::Maximize as usize] else {
        return;
    };
    let style: usize = msg_send![w.window, styleMask];
    if !titled(w, style) {
        return;
    }
    let button = control(w, Button::Maximize);
    if !button.is_null() {
        let _: () = msg_send![button, setEnabled: Bool::new(enabled && style & RESIZABLE != 0)];
    }
}

unsafe fn read(w: &WindowEntry, button: Button) -> i32 {
    let style: usize = msg_send![w.window, styleMask];
    if !titled(w, style) {
        return 0;
    }
    if style & button.style_flag() == 0 {
        return 1;
    }
    let control = control(w, button);
    if control.is_null() {
        return 0;
    }
    let enabled: Bool = msg_send![control, isEnabled];
    if enabled.as_bool() {
        2
    } else {
        1
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_caption_button(id: i32, button: i32, value: i32) -> i32 {
    let button = match button {
        0 => Button::Minimize,
        1 => Button::Maximize,
        2 => Button::Close,
        _ => return 0,
    };
    if !(-1..=1).contains(&value) || MainThreadMarker::new().is_none() || is_quitting() {
        return 0;
    }
    let Some(w) = entry(id) else { return 0 };
    let current = read(&w, button);
    if value == -1 || current == 0 {
        return current;
    }
    let style: usize = msg_send![w.window, styleMask];
    // A zoom preference never makes a fixed-size window resizable.
    if matches!(button, Button::Maximize) && style & RESIZABLE == 0 {
        return current;
    }
    let mut preferences = w.caption_buttons.get();
    preferences[button as usize] = Some(value == 1);
    w.caption_buttons.set(preferences);
    let next = with_preferences(&w, style);
    if style != next {
        let _: () = msg_send![w.window, setStyleMask: next];
    }
    if is_quitting() || entry(id).is_none_or(|current| !Rc::ptr_eq(&current, &w)) {
        return 0;
    }
    apply_zoom(&w);
    read(&w, button)
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::{webview, window};
    use crate::abi::{SP_DECORATIONS, SP_RESIZABLE};
    use std::ptr::null;

    const ID: i32 = 730;
    const PEER: i32 = 731;
    let create = |id| {
        assert_eq!(
            webview::sp_create_window(
                id,
                c"Caption fixture".as_ptr(),
                300,
                180,
                c"about:blank".as_ptr(),
                null(),
                0,
                0,
                c"".as_ptr(),
                0
            ),
            1
        );
    };
    assert_eq!(sp_caption_button(ID, 0, -1), 0);
    create(ID);
    create(PEER);
    let w = entry(ID).expect("caption fixture window");
    assert_eq!(sp_caption_button(ID, -1, 0), 0);
    assert_eq!(sp_caption_button(ID, 0, 2), 0);
    for button in 0..3 {
        assert_eq!(sp_caption_button(ID, button, -1), 2);
        assert_eq!(sp_caption_button(ID, button, 0), 1);
        assert_eq!(sp_caption_button(ID, button, -1), 1);
        assert_eq!(sp_caption_button(PEER, button, -1), 2);
    }
    let style: usize = msg_send![w.window, styleMask];
    assert_eq!(style & (CLOSABLE | MINIMIZABLE), 0);
    assert_ne!(style & RESIZABLE, 0);
    let zoom: Bool = msg_send![control(&w, Button::Maximize), isEnabled];
    assert!(!zoom.as_bool());

    assert_eq!(window::sp_control(ID, SP_DECORATIONS, 0, 0, null()), 1);
    for button in 0..3 {
        assert_eq!(sp_caption_button(ID, button, -1), 0);
    }
    assert_eq!(window::sp_control(ID, SP_DECORATIONS, 1, 0, null()), 1);
    assert_eq!(window::sp_control(ID, SP_RESIZABLE, 0, 0, null()), 1);
    assert_eq!(sp_caption_button(ID, 1, 1), 1);
    assert_eq!(window::sp_control(ID, SP_RESIZABLE, 1, 0, null()), 1);
    for button in 0..3 {
        assert_eq!(sp_caption_button(ID, button, -1), 1);
    }

    // AppKit owns the transition. Model an exit that rebuilt the controls before
    // it notified the adapter, using the same delegate path as a real exit.
    let _: () = msg_send![w.delegate, windowWillEnterFullScreen: null_mut::<AnyObject>()];
    assert_eq!(sp_caption_button(ID, 1, -1), 0);
    let restored: usize = msg_send![w.window, styleMask];
    let _: () = msg_send![w.window, setStyleMask: restored | CLOSABLE | MINIMIZABLE];
    let _: () = msg_send![w.delegate, windowDidExitFullScreen: null_mut::<AnyObject>()];
    for button in 0..3 {
        assert_eq!(sp_caption_button(ID, button, -1), 1);
        assert_eq!(sp_caption_button(ID, button, 1), 2);
    }

    assert_eq!(sp_caption_button(ID, 2, 0), 1);
    webview::sp_close(ID);
    assert!(entry(ID).is_none());
    assert_eq!(sp_caption_button(ID, 2, -1), 0);
    webview::sp_close(PEER);
    println!("PASS: AppKit caption controls, style changes, peer isolation and programmatic close");
}
