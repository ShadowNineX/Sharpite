use super::*;
use crate::{
    abi::{SP_FULLSCREEN, SP_TOPMOST},
    macos::{simple_fullscreen, webview, window},
};
use objc2::{class, runtime::Bool};
use objc2_foundation::{NSPoint, NSRect, NSSize};
use std::ptr::null;

pub(in crate::macos) unsafe fn probe() {
    const HIDDEN: i32 = 795;
    const TARGET: i32 = 796;
    const PEER: i32 = 797;
    const RETRIED: i32 = 798;

    // Apply every public level to a real window that is never ordered in.
    let frame = NSRect::new(NSPoint::new(0.0, 0.0), NSSize::new(300.0, 180.0));
    let hidden: *mut AnyObject = msg_send![class!(NSWindow), alloc];
    let hidden: *mut AnyObject = msg_send![hidden, initWithContentRect: frame,
        styleMask: NSWindowStyleMask::Titled.0, backing: 2usize, defer: Bool::NO];
    assert!(!hidden.is_null());
    let levels = [
        NSNormalWindowLevel,
        NSFloatingWindowLevel,
        NSTornOffMenuWindowLevel,
        NSModalPanelWindowLevel,
        NSMainMenuWindowLevel,
        NSStatusWindowLevel,
        NSPopUpMenuWindowLevel,
        NSScreenSaverWindowLevel,
    ];
    assert_eq!(sp_mac_window_level_prepare(0, 1), 0);
    assert_eq!(sp_mac_window_level_prepare(HIDDEN, -1), 0);
    assert_eq!(sp_mac_window_level_prepare(HIDDEN, 8), 0);
    for (index, selected) in levels.into_iter().enumerate() {
        assert_eq!(sp_mac_window_level_prepare(HIDDEN, index as i32), 1);
        assert_eq!(sp_mac_window_level_prepare(HIDDEN, 0), 0);
        assert!(apply_prepared(HIDDEN, hidden, false));
        assert_eq!(level(hidden), selected);
        let visible: Bool = msg_send![hidden, isVisible];
        assert!(!visible.as_bool());
    }
    assert_eq!(sp_mac_window_level_prepare(HIDDEN, 1), 1);
    assert!(!apply_prepared(HIDDEN, hidden, true));
    assert_eq!(level(hidden), NSScreenSaverWindowLevel);
    let _: () = msg_send![hidden, release];

    let create = |id, width| {
        webview::sp_create_window(
            id,
            c"Sharpite window level fixture".as_ptr(),
            width,
            180,
            c"about:blank".as_ptr(),
            null(),
            0,
            0,
            c"".as_ptr(),
            0,
        )
    };
    assert_eq!(sp_mac_window_level_prepare(RETRIED, 3), 1);
    assert_eq!(create(RETRIED, 0), 0);
    assert!(entry(RETRIED).is_none());
    assert_eq!(sp_mac_window_level_prepare(RETRIED, 0), 0);
    sp_mac_window_level_cancel(RETRIED);
    assert_eq!(create(RETRIED, 300), 1);
    assert_eq!(level(entry(RETRIED).unwrap().window), NSNormalWindowLevel);
    webview::sp_close(RETRIED);

    assert_eq!(sp_mac_window_level_prepare(TARGET, 3), 1);
    assert_eq!(create(TARGET, 300), 1);
    assert_eq!(create(PEER, 300), 1);
    let target = entry(TARGET).expect("ordinary window level target");
    let peer = entry(PEER).expect("ordinary window level peer");
    assert_eq!(sp_mac_window_level_prepare(TARGET, 0), 0);
    let target_visible: Bool = msg_send![target.window, isVisible];
    let peer_visible: Bool = msg_send![peer.window, isVisible];
    assert!(target_visible.as_bool() && peer_visible.as_bool());
    assert_eq!(level(target.window), NSModalPanelWindowLevel);
    assert_eq!(level(peer.window), NSNormalWindowLevel);
    assert!(!is_topmost(level(target.window)));

    assert_eq!(simple_fullscreen::sp_window_simple_fullscreen(TARGET, 1), 1);
    assert!(target.simple_fullscreen.active());
    assert_eq!(level(target.window), NSModalPanelWindowLevel);
    assert_eq!(sp_window_keep_below(TARGET, 1), 0);
    assert_eq!(window::sp_control(TARGET, SP_FULLSCREEN, 0, 0, null()), 1);
    assert!(!target.simple_fullscreen.active());
    assert_eq!(level(target.window), NSModalPanelWindowLevel);

    let set_topmost = |enabled| window::sp_control(TARGET, SP_TOPMOST, enabled, 0, null());
    assert_eq!(set_topmost(0), 1);
    assert_eq!(level(target.window), NSModalPanelWindowLevel);
    assert_eq!(set_topmost(1), 1);
    assert_eq!(level(target.window), NSFloatingWindowLevel);
    assert!(is_topmost(level(target.window)));
    assert_eq!(sp_window_keep_below(TARGET, 1), 1);
    assert_eq!(level(target.window), BELOW_NORMAL);
    assert_eq!(set_topmost(0), 1);
    assert_eq!(level(target.window), BELOW_NORMAL);
    assert_eq!(sp_window_keep_below(TARGET, 0), 1);
    assert_eq!(level(target.window), NSNormalWindowLevel);
    assert_eq!(level(peer.window), NSNormalWindowLevel);
    drop(target);
    drop(peer);
    webview::sp_close(TARGET);
    webview::sp_close(PEER);
    assert!(entry(TARGET).is_none());
    assert!(entry(PEER).is_none());
    println!("PASS: macOS named AppKit startup window levels, hidden high levels, isolated peers and same-space fullscreen restoration");
}
