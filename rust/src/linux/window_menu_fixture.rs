use super::*;
use std::{
    cell::RefCell,
    ffi::{c_char, CStr},
    time::{Duration, Instant},
};

thread_local! {
    static MENU_EVENTS: RefCell<Vec<(i32, u8)>> = const { RefCell::new(Vec::new()) };
}

unsafe extern "C" fn event(id: i32, kind: i32, value: *const c_char, _: *const c_char) -> i32 {
    if kind == SP_MENU {
        let index = CStr::from_ptr(value).to_bytes();
        assert_eq!(index.len(), 1);
        MENU_EVENTS.with_borrow_mut(|events| events.push((id, index[0])));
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

unsafe fn open(id: i32, title: &CStr) -> *mut SharpiteWindow {
    assert_eq!(private_sessions::sp_private_webview_prepare(id), 1);
    assert_eq!(
        sp_create_window(
            id,
            title.as_ptr(),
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
    let window = lookup(id);
    assert!(!window.is_null());
    window
}

unsafe fn content_y(window: *mut SharpiteWindow) -> Option<i32> {
    let mut x = 0;
    let mut y = 0;
    (gtk_widget_translate_coordinates((*window).surface, (*window).box_, 0, 0, &mut x, &mut y) != 0)
        .then_some(y)
}

unsafe fn activate(window: *mut SharpiteWindow, key: u32) -> bool {
    gtk_accel_groups_activate((*window).window.cast(), key, GDK_CONTROL_MASK) != 0
}

#[test]
#[ignore = "requires an isolated X11 or Wayland display"]
fn gtk3_window_menu_visibility_preserves_layout_and_shortcuts() {
    assert_eq!(
        std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
        Ok("1")
    );
    unsafe {
        assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
        assert_eq!(sp_gtk_menu_visible(1), -1);
        let primary = open(1, c"Primary menu fixture");
        let peer = open(2, c"Peer menu fixture");
        assert_eq!(sp_gtk_menu_visible(1), 0);
        assert_eq!(sp_gtk_set_menu_visible(1, 0), 0);
        let initial = c"0\t2\t0\t\tFile\n1\t0\t2\ts\tSave\n1\t16\t2\td\tDisabled";
        assert_eq!(sp_menu(1, initial.as_ptr()), 1);
        assert_eq!(sp_menu(2, initial.as_ptr()), 1);
        assert_eq!(sp_gtk_set_menu_visible(1, 2), 0);
        assert_eq!(sp_gtk_menu_visible(1), 1);
        wait_for("menu layout", || content_y(primary).is_some_and(|y| y > 0));
        let save = gdk_keyval_from_name(c"s".as_ptr());
        let disabled = gdk_keyval_from_name(c"d".as_ptr());
        let reload = gdk_keyval_from_name(c"r".as_ptr());
        assert!(activate(primary, save));
        assert!(!activate(primary, disabled));

        assert_eq!(sp_gtk_set_menu_visible(1, 0), 1);
        assert_eq!(sp_gtk_set_menu_visible(1, 0), 1);
        assert_eq!(sp_gtk_menu_visible(1), 0);
        assert_eq!(sp_gtk_menu_visible(2), 1);
        wait_for("the webview to reclaim the hidden bar", || {
            content_y(primary) == Some(0)
        });
        assert!(activate(primary, save));
        assert!(!activate(primary, disabled));
        assert!(activate(peer, save));

        sp_hide(1);
        assert!(!activate(primary, save));
        sp_show(1);
        assert_eq!(sp_gtk_menu_visible(1), 0);
        assert_eq!(gtk_widget_get_mapped((*primary).menu), 0);

        let replacement = c"0\t2\t0\t\tTools\n1\t0\t2\tr\tReload";
        assert_eq!(sp_menu(1, replacement.as_ptr()), 1);
        assert_eq!(sp_gtk_menu_visible(1), 0);
        assert_eq!(gtk_widget_get_mapped((*primary).menu), 0);
        assert!(!activate(primary, save));
        assert!(activate(primary, reload));
        assert_eq!(sp_gtk_set_menu_visible(1, 1), 1);
        assert_eq!(sp_gtk_set_menu_visible(1, 1), 1);
        assert_eq!(sp_gtk_menu_visible(1), 1);
        wait_for("restored menu layout", || {
            content_y(primary).is_some_and(|y| y > 0)
        });
        assert!(activate(primary, reload));
        assert_eq!(sp_gtk_menu_visible(2), 1);
        assert_eq!(
            MENU_EVENTS.with_borrow(Clone::clone),
            [(1, b'1'), (1, b'1'), (2, b'1'), (1, b'1'), (1, b'1')]
        );

        sp_close(1);
        wait_for("the first window to close", || lookup(1).is_null());
        assert_eq!(sp_gtk_menu_visible(1), -1);
        assert_eq!(sp_gtk_set_menu_visible(1, 1), 0);
        sp_quit();
        wait_for("the peer to close", || lookup(2).is_null());
        println!("PASS: GTK3 menu visibility preserves layout, replacement, peer isolation and native accelerators");
    }
}
