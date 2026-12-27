use super::*;
use std::ffi::{c_ulong, CStr};

pub(super) const TOPMOST_KEY: &CStr = c"sp-topmost";
const BELOW: &CStr = c"_NET_WM_STATE_BELOW";

#[no_mangle]
pub unsafe extern "C" fn sp_window_keep_below(id: i32, value: i32) -> i32 {
    if !matches!(value, -1..=1) || QUITTING != 0 {
        return 0;
    }
    let window = lookup(id);
    if window.is_null() || !supports_keep_below((*window).window) {
        return 0;
    }
    let widget = (*window).window;
    if value == -1 {
        return observed_x11_state(widget, BELOW).map_or(0, |below| 1 + below as i32);
    }

    // GTK clears its keep-above hint when enabling keep-below. Keep the
    // existing application-facing topmost state in sync with that request.
    if value == 1 {
        g_object_set_data(widget.cast(), TOPMOST_KEY.as_ptr(), null_mut());
    }
    gtk_window_set_keep_below(widget.cast(), value);
    1
}

unsafe fn supports_keep_below(widget: *mut GtkWidget) -> bool {
    g_type_check_instance_is_a(
        gtk_widget_get_display(widget).cast(),
        gdk_x11_display_get_type(),
    ) != 0
        && gdk_x11_screen_supports_net_wm_hint(
            gtk_widget_get_screen(widget),
            gdk_atom_intern_static_string(BELOW.as_ptr()),
        ) != 0
}

unsafe fn observed_x11_state(widget: *mut GtkWidget, state_name: &CStr) -> Option<bool> {
    let surface = gtk_widget_get_window(widget);
    if surface.is_null() {
        return None;
    }
    let display = gtk_widget_get_display(widget);
    let xdisplay = gdk_x11_display_get_xdisplay(display);
    let xid = gdk_x11_window_get_xid(surface);
    let state = gdk_x11_get_xatom_by_name_for_display(display, c"_NET_WM_STATE".as_ptr());
    let atom = gdk_x11_get_xatom_by_name_for_display(display, c"ATOM".as_ptr());
    let wanted = gdk_x11_get_xatom_by_name_for_display(display, state_name.as_ptr());
    let (mut value_type, mut bits, mut len, mut after, mut bytes) = (0, 0, 0, 0, null_mut());
    gdk_x11_display_error_trap_push(display);
    let status = XGetWindowProperty(
        xdisplay,
        xid,
        state,
        0,
        64,
        0,
        atom,
        &mut value_type,
        &mut bits,
        &mut len,
        &mut after,
        &mut bytes,
    );
    let xerror = gdk_x11_display_error_trap_pop(display);
    let observed = if status != 0 || xerror != 0 || after != 0 {
        None
    } else if value_type == 0 || (value_type == atom && bits == 32 && len == 0) {
        Some(false)
    } else if value_type == atom && bits == 32 && !bytes.is_null() {
        // Xlib returns each format-32 atom in a native unsigned long slot.
        Some(std::slice::from_raw_parts(bytes.cast::<c_ulong>(), len as usize).contains(&wanted))
    } else {
        None
    };
    if !bytes.is_null() {
        XFree(bytes.cast());
    }
    observed
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{Duration, Instant};

    unsafe extern "C" fn event(_: i32, _: i32, _: *const c_char, _: *const c_char) -> i32 {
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

    unsafe extern "C" fn upload(
        _: i32,
        _: *const c_char,
        _: *mut c_void,
        _: sp_read_body_fn,
    ) -> i32 {
        0
    }

    unsafe fn wait_for(description: &str, observed: impl Fn() -> bool) {
        let deadline = Instant::now() + Duration::from_secs(8);
        while !observed() {
            g_main_context_iteration(null_mut(), 0);
            assert!(Instant::now() < deadline, "Expected {description}");
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    #[test]
    #[ignore = "requires an isolated X11 window manager or native Wayland session"]
    fn window_keep_below_checks_live_wm_and_preserves_opposite_mode() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        let supported = match std::env::var("SHARPITE_TEST_EXPECT_KEEP_BELOW").as_deref() {
            Ok("1") => true,
            Ok("0") => false,
            _ => panic!("Set SHARPITE_TEST_EXPECT_KEEP_BELOW for the selected display"),
        };
        unsafe {
            assert_eq!(sp_chromium_mode(), 1);
            assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
            for id in [1, 2] {
                assert_eq!(
                    sp_create_window(
                        id,
                        c"Sharpite keep-below probe".as_ptr(),
                        240,
                        160,
                        c"about:blank".as_ptr(),
                        null(),
                        0,
                        0,
                        c"".as_ptr(),
                        0,
                    ),
                    1
                );
            }
            assert_eq!(sp_window_keep_below(0, -1), 0);
            assert_eq!(sp_window_keep_below(1, -2), 0);
            assert_eq!(sp_window_keep_below(1, 2), 0);
            if supported {
                let widget = (*lookup(1)).window;
                let peer = (*lookup(2)).window;
                for widget in [widget, peer] {
                    let screen = gtk_widget_get_screen(widget);
                    let surface = gtk_widget_get_window(widget);
                    wait_for("the X11 window manager to adopt the window", || {
                        let stack = gdk_screen_get_window_stack(screen);
                        let found = !g_list_find(stack, surface.cast()).is_null();
                        g_list_free_full(stack, Some(g_object_unref));
                        found
                    });
                }
                let above = || observed_x11_state(widget, c"_NET_WM_STATE_ABOVE");
                let set_above = |value| sp_control(1, SP_TOPMOST, value, 0, null());
                assert_eq!(sp_window_keep_below(1, -1), 1);
                assert_eq!(sp_window_keep_below(1, 1), 1);
                wait_for("BELOW to be acknowledged", || {
                    sp_window_keep_below(1, -1) == 2
                });
                assert_eq!(sp_window_keep_below(2, -1), 1);
                assert_eq!(set_above(0), 1);
                // Put a second request behind the removal and wait for its
                // acknowledgement before reading the earlier window state.
                assert_eq!(sp_window_keep_below(2, 1), 1);
                wait_for("the peer's X11 acknowledgement", || {
                    sp_window_keep_below(2, -1) == 2
                });
                assert_eq!(sp_window_keep_below(1, -1), 2);

                assert_eq!(sp_window_keep_below(1, 0), 1);
                wait_for("BELOW to be removed", || sp_window_keep_below(1, -1) == 1);
                assert_eq!(sp_window_keep_below(1, 1), 1);
                wait_for("BELOW to be acknowledged again", || {
                    sp_window_keep_below(1, -1) == 2
                });
                assert_eq!(set_above(1), 1);
                wait_for("ABOVE to replace BELOW", || {
                    above() == Some(true) && sp_window_keep_below(1, -1) == 1
                });
                assert_eq!(sp_window_keep_below(1, 0), 1);
                assert_eq!(sp_window_keep_below(2, 0), 1);
                wait_for("the peer's second X11 acknowledgement", || {
                    sp_window_keep_below(2, -1) == 1
                });
                assert_eq!(above(), Some(true));
                assert!(!g_object_get_data(widget.cast(), TOPMOST_KEY.as_ptr()).is_null());

                assert_eq!(sp_window_keep_below(1, 1), 1);
                wait_for("BELOW to replace ABOVE", || {
                    above() == Some(false) && sp_window_keep_below(1, -1) == 2
                });
                assert!(g_object_get_data(widget.cast(), TOPMOST_KEY.as_ptr()).is_null());
                assert_eq!(sp_window_keep_below(1, 0), 1);
                wait_for("normal ordering to be restored", || {
                    sp_window_keep_below(1, -1) == 1
                });
                assert_eq!(above(), Some(false));
                println!(
                    "PASS: X11 acknowledged keep-below, restoration and keep-above transitions"
                );
            } else {
                for value in [-1, 0, 1] {
                    assert_eq!(sp_window_keep_below(1, value), 0);
                }
                println!("PASS: keep-below is unavailable without an X11 window manager that supports it");
            }
            sp_close(1);
            wait_for("programmatic window close", || lookup(1).is_null());
            assert_eq!(sp_window_keep_below(1, -1), 0);
            sp_quit();
            wait_for("GTK shutdown", || lookup(2).is_null());
        }
    }
}
