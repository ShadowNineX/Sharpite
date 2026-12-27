use super::*;

#[no_mangle]
pub unsafe extern "C" fn sp_window_input_enabled(id: i32, value: i32) -> i32 {
    if !matches!(value, -1..=1) || QUITTING != 0 {
        return 0;
    }
    let window = lookup(id);
    if window.is_null() {
        return 0;
    }
    let widget = (*window).window;
    let read = || 1 + (gtk_widget_get_sensitive(widget) != 0) as i32;
    if value == -1 {
        return read();
    }

    // GTK propagates effective sensitivity to descendants while retaining
    // their individual flags. The widget can run signal handlers as it changes.
    g_object_ref(widget.cast());
    gtk_widget_set_sensitive(widget, value);
    let result = if lookup(id) == window && (*window).window == widget && QUITTING == 0 {
        read()
    } else {
        0
    };
    g_object_unref(widget.cast());
    result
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

    unsafe fn setup() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        assert_eq!(sp_chromium_mode(), 1);
        assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
    }

    unsafe fn open(id: i32) -> *mut SharpiteWindow {
        assert_eq!(
            sp_create_window(
                id,
                c"Sharpite input-enabled probe".as_ptr(),
                230,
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
        lookup(id)
    }

    unsafe fn close(id: i32) {
        sp_close(id);
        let deadline = Instant::now() + Duration::from_secs(5);
        while !lookup(id).is_null() {
            g_main_context_iteration(null_mut(), 0);
            assert!(Instant::now() < deadline, "GTK test window did not close");
        }
    }

    #[test]
    #[ignore = "requires an isolated X11 or Wayland desktop"]
    fn window_input_enabled_preserves_child_and_peer_state() {
        unsafe {
            setup();
            let primary = open(1);
            let peer = open(2);
            // A transient owner relation does not make the peer a GTK child.
            gtk_window_set_transient_for((*peer).window.cast(), (*primary).window.cast());
            let child = gtk_button_new();
            gtk_box_pack_start((*primary).box_.cast(), child, 0, 0, 0);
            let already_disabled = gtk_button_new();
            gtk_box_pack_start((*primary).box_.cast(), already_disabled, 0, 0, 0);
            gtk_widget_set_sensitive(already_disabled, 0);

            assert_eq!(sp_window_input_enabled(0, -1), 0);
            assert_eq!(sp_window_input_enabled(1, -2), 0);
            assert_eq!(sp_window_input_enabled(1, 2), 0);
            assert_eq!(sp_window_input_enabled(1, -1), 2);
            assert_eq!(sp_window_input_enabled(2, -1), 2);
            assert_eq!(sp_window_input_enabled(1, 0), 1);
            assert_eq!(sp_window_input_enabled(1, -1), 1);
            assert_eq!(gtk_widget_get_sensitive((*primary).window), 0);
            assert_eq!(gtk_widget_is_sensitive(child), 0);
            assert_ne!(gtk_widget_get_sensitive(child), 0);
            assert_ne!(gtk_widget_is_sensitive((*peer).surface), 0);
            assert_eq!(sp_window_input_enabled(2, -1), 2);

            assert_eq!(sp_window_input_enabled(1, 1), 2);
            assert_eq!(sp_window_input_enabled(1, -1), 2);
            assert_ne!(gtk_widget_is_sensitive(child), 0);
            assert_eq!(gtk_widget_is_sensitive(already_disabled), 0);
            assert_eq!(sp_window_input_enabled(1, 0), 1);
            close(1);
            assert_eq!(sp_window_input_enabled(1, -1), 0);
            assert_eq!(sp_window_input_enabled(2, -1), 2);
            close(2);
            println!("PASS: GTK input sensitivity, per-child state, independent transient peer, and programmatic close");
        }
    }

    #[cfg(feature = "linux-fixtures")]
    mod x11 {
        use super::*;
        use std::{
            ffi::CStr,
            sync::atomic::{AtomicUsize, Ordering},
        };

        static CLICKS: AtomicUsize = AtomicUsize::new(0);

        unsafe extern "C" fn clicked(_: *mut GtkButton, _: gpointer) {
            CLICKS.fetch_add(1, Ordering::Relaxed);
        }

        unsafe fn pump() {
            let deadline = Instant::now() + Duration::from_millis(100);
            while Instant::now() < deadline {
                while g_main_context_iteration(null_mut(), 0) != 0 {}
                std::thread::sleep(Duration::from_millis(2));
            }
        }

        unsafe fn send_input(
            window: *mut GtkWidget,
            button: *mut GtkWidget,
            entry: *mut GtkWidget,
            key: KeySym,
        ) {
            let display = gtk_widget_get_display(window);
            let x = gdk_x11_display_get_xdisplay(display);
            let xid = gdk_x11_window_get_xid(gtk_widget_get_window(window));
            let root = XDefaultRootWindow(x);
            let (mut local_x, mut local_y) = (0, 0);
            assert_ne!(
                gtk_widget_translate_coordinates(
                    button,
                    window,
                    gtk_widget_get_allocated_width(button) / 2,
                    gtk_widget_get_allocated_height(button) / 2,
                    &mut local_x,
                    &mut local_y,
                ),
                0
            );
            let (mut root_x, mut root_y, mut child) = (0, 0, 0);
            assert_ne!(
                XTranslateCoordinates(
                    x,
                    xid,
                    root,
                    local_x,
                    local_y,
                    &mut root_x,
                    &mut root_y,
                    &mut child
                ),
                0
            );
            assert_eq!(
                child, xid,
                "the private Xvfb pointer must target the fixture window"
            );
            assert_ne!(
                XTestFakeMotionEvent(x, XDefaultScreen(x), root_x, root_y, 0),
                0
            );
            assert_ne!(XTestFakeButtonEvent(x, 1, 1, 0), 0);
            assert_ne!(XTestFakeButtonEvent(x, 1, 0, 0), 0);
            XSync(x, 0);
            pump();

            gtk_window_set_focus(window.cast(), entry);
            XSetInputFocus(x, xid, RevertToParent as i32, CurrentTime as _);
            XSync(x, 0);
            pump();
            let (mut focus, mut revert) = (0, 0);
            XGetInputFocus(x, &mut focus, &mut revert);
            assert_eq!(
                focus, xid,
                "the server must target the fixture window for keyboard input"
            );
            let code = u32::from(XKeysymToKeycode(x, key));
            assert_ne!(code, 0);
            assert_ne!(XTestFakeKeyEvent(x, code, 1, 0), 0);
            assert_ne!(XTestFakeKeyEvent(x, code, 0, 0), 0);
            XSync(x, 0);
            pump();
        }

        #[test]
        #[ignore = "requires a private Xvfb display with XTEST and no window manager"]
        fn x11_window_input_enabled_blocks_real_pointer_and_keyboard() {
            let display = std::env::var("DISPLAY").expect("private X11 display");
            assert_eq!(
                std::env::var("SHARPITE_HOTKEY_TEST_DISPLAY").as_deref(),
                Ok(display.as_str())
            );
            unsafe {
                setup();
                let window = open(1);
                let widget = (*window).window;
                let display = gtk_widget_get_display(widget);
                assert_ne!(
                    g_type_check_instance_is_a(display.cast(), gdk_x11_display_get_type()),
                    0
                );
                gtk_window_move(widget.cast(), 90, 90);
                let button = gtk_button_new_with_label(c"Count native clicks".as_ptr());
                let entry = gtk_entry_new();
                gtk_box_pack_start((*window).box_.cast(), button, 0, 0, 0);
                gtk_box_pack_start((*window).box_.cast(), entry, 0, 0, 0);
                g_signal_connect_data(
                    button.cast(),
                    c"clicked".as_ptr(),
                    Some(std::mem::transmute::<
                        unsafe extern "C" fn(*mut GtkButton, gpointer),
                        unsafe extern "C" fn(),
                    >(clicked)),
                    null_mut(),
                    None,
                    0,
                );
                gtk_widget_show_all(widget);
                pump();
                let text = || {
                    CStr::from_ptr(gtk_entry_get_text(entry.cast()))
                        .to_bytes()
                        .to_vec()
                };
                send_input(widget, button, entry, XK_a as KeySym);
                assert_eq!(CLICKS.load(Ordering::Relaxed), 1);
                assert_eq!(text(), b"a");

                assert_eq!(sp_window_input_enabled(1, 0), 1);
                send_input(widget, button, entry, XK_b as KeySym);
                assert_eq!(CLICKS.load(Ordering::Relaxed), 1);
                assert_eq!(text(), b"a");

                assert_eq!(sp_window_input_enabled(1, 1), 2);
                send_input(widget, button, entry, XK_c as KeySym);
                assert_eq!(CLICKS.load(Ordering::Relaxed), 2);
                assert!(text().ends_with(b"c"));
                close(1);
                println!("PASS: real XTEST mouse clicks and key presses delivered, blocked, and restored");
            }
        }
    }
}
