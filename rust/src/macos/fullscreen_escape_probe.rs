use super::{native_fullscreen, sp_mac_fullscreen_escape_cancel, sp_mac_fullscreen_escape_prepare};
use crate::macos::{entry, probe::pump, simple_fullscreen, webview, WindowEntry};
use objc2::{msg_send, runtime::AnyObject};
use std::{
    ptr::null,
    time::{Duration, Instant},
};

unsafe fn wait_for_fullscreen(window: &WindowEntry, expected: bool, phase: &str) {
    let deadline = Instant::now() + Duration::from_secs(8);
    while native_fullscreen(window.window) != expected || window.fullscreen_transition.get() {
        assert!(Instant::now() < deadline, "timed out waiting for {phase}");
        pump(0.03);
    }
}

pub(in crate::macos) unsafe fn run() {
    const OPT_IN: i32 = 765;
    const CONTROL: i32 = 766;
    let create = |id| {
        assert_eq!(
            webview::sp_create_window(
                id,
                c"Full-screen Escape fixture".as_ptr(),
                300,
                180,
                c"about:blank".as_ptr(),
                null(),
                0,
                0,
                c"".as_ptr(),
                0,
            ),
            1
        );
        entry(id).expect("full-screen Escape fixture")
    };

    assert_eq!(sp_mac_fullscreen_escape_prepare(0), 0);
    assert_eq!(sp_mac_fullscreen_escape_prepare(CONTROL), 1);
    sp_mac_fullscreen_escape_cancel(CONTROL);
    let control = create(CONTROL);
    assert!(!control.prevent_fullscreen_escape);
    assert_eq!(sp_mac_fullscreen_escape_prepare(CONTROL), 0);
    webview::sp_show(CONTROL);
    pump(0.3);
    let _: () = msg_send![control.window, toggleFullScreen: null::<AnyObject>()];
    wait_for_fullscreen(&control, true, "default window native full-screen entry");
    let _: () = msg_send![control.window, cancelOperation: null::<AnyObject>()];
    wait_for_fullscreen(
        &control,
        false,
        "default window native exit after cancelOperation:",
    );
    webview::sp_close(CONTROL);

    assert_eq!(sp_mac_fullscreen_escape_prepare(OPT_IN), 1);
    assert_eq!(sp_mac_fullscreen_escape_prepare(OPT_IN), 0);
    let selected = create(OPT_IN);
    assert!(selected.prevent_fullscreen_escape);
    webview::sp_show(OPT_IN);
    pump(0.3);
    assert_eq!(simple_fullscreen::sp_window_simple_fullscreen(OPT_IN, 1), 1);
    assert!(selected.simple_fullscreen.active());
    assert!(!native_fullscreen(selected.window));
    let _: () = msg_send![selected.window, cancelOperation: null::<AnyObject>()];
    assert!(selected.simple_fullscreen.active());
    assert_eq!(simple_fullscreen::sp_window_simple_fullscreen(OPT_IN, 0), 1);

    let _: () = msg_send![selected.window, toggleFullScreen: null::<AnyObject>()];
    wait_for_fullscreen(&selected, true, "opt-in window native full-screen entry");
    let _: () = msg_send![selected.window, cancelOperation: null::<AnyObject>()];
    pump(1.0);
    assert!(native_fullscreen(selected.window) && !selected.fullscreen_transition.get());
    let _: () = msg_send![selected.window, toggleFullScreen: null::<AnyObject>()];
    wait_for_fullscreen(&selected, false, "opt-in window explicit native exit");
    webview::sp_close(OPT_IN);

    println!("PASS: AppKit full-screen Escape policy, default cancel and explicit exit");
}
