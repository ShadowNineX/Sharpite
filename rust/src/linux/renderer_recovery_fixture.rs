use super::*;
use std::{
    cell::RefCell,
    ffi::{c_char, CStr},
    time::{Duration, Instant},
};

thread_local! {
    static EVENTS_SEEN: RefCell<Vec<(i32, i32)>> = const { RefCell::new(Vec::new()) };
}

unsafe extern "C" fn event(id: i32, kind: i32, _: *const c_char, _: *const c_char) -> i32 {
    if matches!(kind, SP_READY | SP_PROCESS_LOST | SP_CLOSED) {
        EVENTS_SEEN.with_borrow_mut(|events| events.push((id, kind)));
    }
    0
}

unsafe extern "C" fn asset(
    _: i32,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *mut c_void,
    _: sp_asset_reply_fn,
) {
}

unsafe extern "C" fn upload(_: i32, _: *const c_char, _: *mut c_void, _: sp_read_body_fn) -> i32 {
    0
}

unsafe fn wait_for(description: &str, ready: impl Fn() -> bool) {
    let deadline = Instant::now() + Duration::from_secs(8);
    while !ready() {
        assert!(
            Instant::now() < deadline,
            "timed out waiting for {description}"
        );
        g_main_context_iteration(null_mut(), 0);
        std::thread::sleep(Duration::from_millis(5));
    }
}

unsafe fn open(id: i32, url: &CStr, title: &CStr) -> *mut WebKitWebView {
    assert_eq!(private_sessions::sp_private_webview_prepare(id), 1);
    assert_eq!(
        sp_create_window(
            id,
            title.as_ptr(),
            300,
            180,
            url.as_ptr(),
            null(),
            0,
            0,
            c"".as_ptr(),
            0
        ),
        1
    );
    let view = (*lookup(id)).view;
    assert!(!view.is_null());
    wait_for("the local page to load", || {
        EVENTS_SEEN.with_borrow(|events| events.contains(&(id, SP_READY)))
            && g_strcmp0(webkit_web_view_get_title(view), title.as_ptr()) == 0
    });
    view
}

#[test]
#[ignore = "requires an isolated X11 or Wayland desktop with a real WebKitGTK renderer"]
fn webkit_renderer_loss_allows_a_replacement_view() {
    assert_eq!(
        std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
        Ok("1")
    );
    unsafe {
        assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
        let original = open(
            1,
            c"data:text/html,%3Ctitle%3EBefore%3C%2Ftitle%3E",
            c"Before",
        );

        webkit_web_view_terminate_web_process(original);
        wait_for("the owned view's process-loss event", || {
            EVENTS_SEEN.with_borrow(|events| events.contains(&(1, SP_PROCESS_LOST)))
        });
        assert_eq!((*lookup(1)).ready, 0);

        sp_close(1);
        wait_for("the original view to close", || lookup(1).is_null());
        open(
            2,
            c"data:text/html,%3Ctitle%3ERecovered%3C%2Ftitle%3E",
            c"Recovered",
        );
        assert_eq!((*lookup(2)).ready, 1);
        assert_eq!(
            EVENTS_SEEN.with_borrow(Clone::clone),
            [
                (1, SP_READY),
                (1, SP_PROCESS_LOST),
                (1, SP_CLOSED),
                (2, SP_READY)
            ]
        );

        sp_quit();
        wait_for("the replacement view to close during shutdown", || {
            lookup(2).is_null()
        });
        println!("PASS: WebKitGTK renderer termination reported one loss and a replacement loaded");
    }
}
