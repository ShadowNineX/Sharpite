//! Opt-in native AppKit integration probe; called on the main thread by the CI runner.
use super::{entry, notch, webview, window};
use crate::abi::*;
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
};
use objc2_foundation::{NSRect, NSSize};
use std::{
    ffi::{c_char, c_void},
    ptr,
    sync::atomic::{AtomicUsize, Ordering},
    time::{Duration, Instant},
};
static CHANGES: AtomicUsize = AtomicUsize::new(0);
extern "C" {
    fn sp_init(events: sp_event_fn, assets: sp_asset_fn, uploads: sp_upload_fn) -> i32;
    fn sp_mac_auth_status(credentials: i32, touch_id: *mut i32) -> i32;
    fn sp_mac_auth_start(
        credentials: i32,
        reason: *const c_char,
        cancel_title: *const c_char,
    ) -> *mut c_void;
}
unsafe extern "C" fn event(id: i32, kind: i32, _: *const c_char, _: *const c_char) -> i32 {
    if id == 701 && kind == SP_WINDOW_CHANGED {
        CHANGES.fetch_add(1, Ordering::Relaxed);
    }
    0
}
unsafe extern "C" fn asset(
    _: i32,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    ctx: *mut c_void,
    reply: sp_asset_reply_fn,
) {
    if let Some(reply) = reply {
        reply(
            ctx,
            404,
            ptr::null(),
            ptr::null(),
            ptr::null(),
            0,
            ptr::null(),
        );
    }
}
unsafe extern "C" fn upload(_: i32, _: *const c_char, _: *mut c_void, _: sp_read_body_fn) -> i32 {
    0
}
unsafe fn pump(seconds: f64) {
    let loop_: *mut AnyObject = msg_send![class!(NSRunLoop), currentRunLoop];
    let until: *mut AnyObject = msg_send![class!(NSDate),dateWithTimeIntervalSinceNow:seconds];
    let _: () = msg_send![loop_,runUntilDate:until];
}
unsafe fn visible(window: *mut AnyObject) -> bool {
    let result: Bool = msg_send![window, isVisible];
    result.as_bool()
}
unsafe fn wait_for_animation(window: *mut AnyObject, expected: bool) {
    // Keep serving AppKit until the completion handler has reported the change.
    // Animation duration alone doesn't bound delivery on a loaded desktop.
    let deadline = Instant::now() + Duration::from_secs(3);
    while CHANGES.load(Ordering::Relaxed) == 0 || visible(window) != expected {
        assert!(
            Instant::now() < deadline,
            "notch animation did not settle (visible = {expected})"
        );
        pump(0.01);
    }
}
unsafe fn create(id: i32, width: i32, height: i32, borderless: i32) {
    assert_eq!(
        webview::sp_create_window(
            id,
            c"Native probe".as_ptr(),
            width,
            height,
            c"about:blank".as_ptr(),
            ptr::null(),
            1,
            borderless,
            c"".as_ptr(),
            0
        ),
        1
    );
}
pub(super) unsafe fn run() {
    let main: Bool = msg_send![class!(NSThread), isMainThread];
    assert!(main.as_bool());
    let _: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
    assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
    for credentials in 0..=1 {
        let mut touch = -1;
        let status = sp_mac_auth_status(credentials, &mut touch);
        assert!((0..=4).contains(&status));
        assert!((0..=1).contains(&touch));
    }
    assert!(sp_mac_auth_start(0, c"".as_ptr(), ptr::null()).is_null());
    assert_eq!(notch::sp_notch_prepare(0, 660, 92, 0, 0, 0.42), 0);
    assert_eq!(notch::sp_notch_prepare(701, 0, 92, 0, 0, 0.42), 0);
    assert_eq!(notch::sp_notch_prepare(701, 660, 92, 0, 1, 0.0), 0);
    assert_eq!(notch::sp_notch_prepare(701, 660, 92, u32::MAX, 1, 0.02), 1);
    assert_eq!(notch::sp_notch_prepare(701, 660, 92, 0, 1, 0.02), 0);
    assert!(notch::prepared(701));
    create(701, 720, 104, 1);
    assert!(!notch::prepared(701));
    let owner = entry(701).expect("notch window");
    assert!(owner.notch);
    let style: usize = msg_send![owner.window, styleMask];
    assert_ne!(style & (1 << 7), 0);
    let movable: Bool = msg_send![owner.window, isMovable];
    let shadow: Bool = msg_send![owner.window, hasShadow];
    assert!(!movable.as_bool() && !shadow.as_bool());
    let frame: NSRect = msg_send![owner.view, frame];
    assert_eq!(
        (
            frame.origin.x,
            frame.origin.y,
            frame.size.width,
            frame.size.height
        ),
        (30.0, 12.0, 660.0, 92.0)
    );
    let root: *mut AnyObject = msg_send![owner.window, contentView];
    let parent: *mut AnyObject = msg_send![owner.view, superview];
    assert_eq!(parent, root);
    assert_eq!(window::sp_control(701, SP_SIZE, 300, 200, c"".as_ptr()), 0);
    assert_eq!(window::sp_control(701, SP_POSITION, 0, 0, c"".as_ptr()), 0);
    assert_eq!(window::sp_set_size_constraints(701, 10, 10, 20, 20), 0);
    assert_eq!(window::sp_extra(701, SP_BACKDROP, 1, c"7".as_ptr()), 0);
    assert_eq!(notch::sp_notch_show(701), 1);
    assert!(visible(owner.window));
    assert_eq!(notch::sp_notch_hide(701), 1);
    CHANGES.store(0, Ordering::Relaxed);
    assert_eq!(notch::sp_notch_show(701), 1);
    wait_for_animation(owner.window, true);
    // A superseded hide completion must never close the panel after the show.
    pump(0.15);
    assert!(visible(owner.window));
    CHANGES.store(0, Ordering::Relaxed);
    assert_eq!(notch::sp_notch_hide(701), 1);
    wait_for_animation(owner.window, false);
    webview::sp_close(701);
    assert!(entry(701).is_none());
    assert_eq!(notch::sp_notch_show(701), 0);
    assert_eq!(notch::sp_notch_hide(701), 0);
    drop(owner);
    assert_eq!(notch::sp_notch_prepare(702, 300, 80, 0, 0, 0.42), 1);
    notch::sp_notch_cancel(702);
    assert!(!notch::prepared(702));
    create(1, 480, 300, 0);
    let owner = entry(1).expect("window");
    let win = owner.window;
    let view = owner.view;
    let key: Bool = msg_send![win, canBecomeKeyWindow];
    let main: Bool = msg_send![win, canBecomeMainWindow];
    assert!(key.as_bool() && main.as_bool());
    assert_eq!(window::sp_extra(1, SP_FOCUSABLE, 0, c"".as_ptr()), 1);
    let key: Bool = msg_send![win, canBecomeKeyWindow];
    let main: Bool = msg_send![win, canBecomeMainWindow];
    assert!(!key.as_bool() && !main.as_bool());
    assert_eq!(window::sp_extra(1, SP_FOCUSABLE, 2, c"".as_ptr()), 0);
    let key: Bool = msg_send![win, canBecomeKeyWindow];
    let main: Bool = msg_send![win, canBecomeMainWindow];
    assert!(!key.as_bool() && !main.as_bool());
    assert_eq!(window::sp_extra(1, SP_FOCUSABLE, 1, c"".as_ptr()), 1);
    let key: Bool = msg_send![win, canBecomeKeyWindow];
    let main: Bool = msg_send![win, canBecomeMainWindow];
    assert!(key.as_bool() && main.as_bool());
    assert_eq!(
        window::sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 1, c"".as_ptr()),
        1
    );
    let ignores: Bool = msg_send![win, ignoresMouseEvents];
    assert!(ignores.as_bool());
    assert_eq!(
        window::sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 2, c"".as_ptr()),
        0
    );
    let ignores: Bool = msg_send![win, ignoresMouseEvents];
    assert!(ignores.as_bool());
    assert_eq!(
        window::sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 0, c"".as_ptr()),
        1
    );
    let ignores: Bool = msg_send![win, ignoresMouseEvents];
    assert!(!ignores.as_bool());

    create(2, 240, 160, 0);
    let child = entry(2).expect("owned window");
    let initial: *mut AnyObject = msg_send![child.window, parentWindow];
    assert!(initial.is_null());
    assert_eq!(window::sp_extra(2, SP_OWNER, 1, c"".as_ptr()), 1);
    let actual: *mut AnyObject = msg_send![child.window, parentWindow];
    assert_eq!(actual, win);
    assert_eq!(window::sp_extra(2, SP_OWNER, 2, c"".as_ptr()), 0);
    assert_eq!(window::sp_extra(2, SP_OWNER, i32::MAX, c"".as_ptr()), 0);
    let actual: *mut AnyObject = msg_send![child.window, parentWindow];
    assert_eq!(actual, win);
    assert_eq!(window::sp_extra(2, SP_OWNER, 0, c"".as_ptr()), 1);
    let detached: *mut AnyObject = msg_send![child.window, parentWindow];
    assert!(detached.is_null());
    webview::sp_close(2);
    assert!(entry(2).is_none());
    drop(child);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 1, c"7".as_ptr()), 1);
    let backdrop = owner.backdrop.get();
    assert!(!backdrop.is_null());
    let material: isize = msg_send![backdrop, material];
    assert_eq!(material, 7);
    let blending: isize = msg_send![backdrop, blendingMode];
    assert_eq!(blending, 0);
    let root: *mut AnyObject = msg_send![win, contentView];
    let view_parent: *mut AnyObject = msg_send![view, superview];
    let back_parent: *mut AnyObject = msg_send![backdrop, superview];
    assert_eq!(view_parent, root);
    assert_eq!(back_parent, root);
    let _: () = msg_send![win,setContentSize:NSSize::new(640.0,420.0)];
    let _: () = msg_send![root, layoutSubtreeIfNeeded];
    let bounds: NSRect = msg_send![root, bounds];
    let vf: NSRect = msg_send![view, frame];
    let bf: NSRect = msg_send![backdrop, frame];
    assert_eq!(vf, bounds);
    assert_eq!(bf, bounds);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 1, c"8".as_ptr()), 0);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 1, c"12".as_ptr()), 1);
    let material: isize = msg_send![backdrop, material];
    assert_eq!(material, 12);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 0, c"".as_ptr()), 1);
    assert!(owner.backdrop.get().is_null());
    let content: *mut AnyObject = msg_send![win, contentView];
    assert_eq!(content, view);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 1, c"0".as_ptr()), 1);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 0, c"".as_ptr()), 1);
    webview::sp_close(1);
    assert!(entry(1).is_none());
    drop(owner);
    super::app::sp_quit();
    println!("PASS: macOS production window, notch, backdrop and authentication readiness");
}
