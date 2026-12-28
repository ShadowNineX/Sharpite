use super::*;

unsafe fn x11_pointer(display: *mut GdkDisplay) -> Option<*mut GdkDevice> {
    if QUITTING != 0
        || display.is_null()
        || g_type_check_instance_is_a(display.cast(), gdk_x11_display_get_type()) == 0
    {
        return None;
    }
    let seat = gdk_display_get_default_seat(display);
    if seat.is_null() {
        return None;
    }
    let pointer = gdk_seat_get_pointer(seat);
    (!pointer.is_null()).then_some(pointer)
}

#[no_mangle]
pub unsafe extern "C" fn sp_cursor_position(x: *mut f64, y: *mut f64) -> i32 {
    if x.is_null() || y.is_null() {
        return 0;
    }
    let Some(pointer) = x11_pointer(gdk_display_get_default()) else {
        return 0;
    };
    let (mut cursor_x, mut cursor_y) = (0., 0.);
    let mut screen = null_mut();
    gdk_device_get_position_double(pointer, &mut screen, &mut cursor_x, &mut cursor_y);
    if screen.is_null() || !cursor_x.is_finite() || !cursor_y.is_finite() {
        return 0;
    }
    *x = cursor_x;
    *y = cursor_y;
    1
}

// Walk the X server's mapped children rather than guessing from GTK's geometry
// alone. A window-manager frame or an embedded Chromium child may be a foreign
// X window even though the point belongs to our client.
unsafe fn owns_location(
    display: *mut GdkDisplay,
    screen: *mut GdkScreen,
    surface: *mut GdkWindow,
    destination: Option<(i32, i32)>,
) -> bool {
    let root = gdk_screen_get_root_window(screen);
    let xdisplay = gdk_x11_display_get_xdisplay(display);
    if root.is_null() || xdisplay.is_null() {
        return false;
    }
    let root = gdk_x11_window_get_xid(root);
    let client = gdk_x11_window_get_xid(surface);
    let mut ancestor = root;
    let mut found = false;
    gdk_x11_display_error_trap_push(display);
    for _ in 0..32 {
        let (mut local_x, mut local_y, mut child) = (0, 0, 0);
        let valid = if let Some((x, y)) = destination {
            XTranslateCoordinates(
                xdisplay,
                root,
                ancestor,
                x,
                y,
                &mut local_x,
                &mut local_y,
                &mut child,
            )
        } else {
            let (mut current_root, mut root_x, mut root_y, mut state) = (0, 0, 0, 0);
            XQueryPointer(
                xdisplay,
                ancestor,
                &mut current_root,
                &mut child,
                &mut root_x,
                &mut root_y,
                &mut local_x,
                &mut local_y,
                &mut state,
            )
        };
        if valid == 0 || child == 0 {
            break;
        }
        if child == client {
            found = true;
            break;
        }
        ancestor = child;
    }
    let error = gdk_x11_display_error_trap_pop(display);
    found && error == 0
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_move_cursor(id: i32, x: f64, y: f64) -> i32 {
    let w = lookup(id);
    if QUITTING != 0 || w.is_null() || !x.is_finite() || !y.is_finite() || x < 0. || y < 0. {
        return 0;
    }
    let widget = (*w).window;
    let content = (*w).surface;
    let window: *mut GtkWindow = widget.cast();
    let display = gtk_widget_get_display(widget);
    let Some(pointer) = x11_pointer(display) else {
        return 0;
    };
    if content.is_null()
        || gtk_widget_get_mapped(content) == 0
        || gtk_window_is_active(window) == 0
        || gtk_window_get_accept_focus(window) == 0
        || gtk_widget_is_sensitive(content) == 0
    {
        return 0;
    }
    let surface = gtk_widget_get_window(widget);
    let (width, height) = (
        f64::from(gtk_widget_get_allocated_width(content)),
        f64::from(gtk_widget_get_allocated_height(content)),
    );
    let (mut content_x, mut content_y) = (0, 0);
    if surface.is_null()
        || x >= width
        || y >= height
        || gtk_widget_translate_coordinates(content, widget, 0, 0, &mut content_x, &mut content_y)
            == 0
    {
        return 0;
    }
    let screen = gdk_window_get_screen(surface);
    if screen.is_null() || !owns_location(display, screen, surface, None) {
        return 0;
    }

    let (mut current_x, mut current_y) = (0., 0.);
    gdk_window_get_device_position_double(
        surface,
        pointer,
        &mut current_x,
        &mut current_y,
        null_mut(),
    );
    let current_x = current_x - f64::from(content_x);
    let current_y = current_y - f64::from(content_y);
    if !(0. ..width).contains(&current_x) || !(0. ..height).contains(&current_y) {
        return 0;
    }
    let (mut origin_x, mut origin_y) = (0, 0);
    if gdk_window_get_origin(surface, &mut origin_x, &mut origin_y) == 0 {
        return 0;
    }
    let (Some(target_x), Some(target_y)) = (
        origin_x
            .checked_add(content_x)
            .and_then(|origin| origin.checked_add(x as i32)),
        origin_y
            .checked_add(content_y)
            .and_then(|origin| origin.checked_add(y as i32)),
    ) else {
        return 0;
    };
    let scale = gdk_window_get_scale_factor(surface);
    // XTranslateCoordinates carries signed 16-bit positions on the wire.
    let pixel = |coordinate: i32| {
        i16::try_from(coordinate.checked_mul(scale)?)
            .ok()
            .map(i32::from)
    };
    let (Some(pixel_x), Some(pixel_y)) = (pixel(target_x), pixel(target_y)) else {
        return 0;
    };
    if scale <= 0 || !owns_location(display, screen, surface, Some((pixel_x, pixel_y))) {
        return 0;
    }
    gdk_device_warp(pointer, screen, target_x, target_y);
    gdk_display_sync(display);
    let (mut actual_x, mut actual_y) = (0, 0);
    let mut actual_screen = null_mut();
    gdk_device_get_position(pointer, &mut actual_screen, &mut actual_x, &mut actual_y);
    i32::from(actual_screen == screen && actual_x == target_x && actual_y == target_y)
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

    struct RestorePointer(*mut GdkDevice, *mut GdkScreen, i32, i32);

    impl Drop for RestorePointer {
        fn drop(&mut self) {
            unsafe {
                gdk_device_warp(self.0, self.1, self.2, self.3);
                gdk_display_sync(gdk_device_get_display(self.0));
            }
        }
    }

    #[test]
    #[ignore = "requires a private X11 window manager or private native Wayland display"]
    fn cursor_position_and_owned_window_movement() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        unsafe {
            assert_ne!(sp_chromium_mode(), 0);
            assert_ne!(sp_init(Some(event), Some(asset), Some(upload)), 0);
            let display = gdk_display_get_default();
            let (mut x, mut y) = (f64::NAN, f64::NAN);
            assert_ne!(
                sp_create_window(
                    1,
                    c"Cursor position probe".as_ptr(),
                    240,
                    160,
                    c"about:blank".as_ptr(),
                    null(),
                    0,
                    0,
                    c"".as_ptr(),
                    0
                ),
                0,
            );
            let Some(pointer) = x11_pointer(display) else {
                assert_eq!(sp_cursor_position(&mut x, &mut y), 0);
                assert!(x.is_nan() && y.is_nan());
                assert_eq!(sp_window_move_cursor(1, 0., 0.), 0);
                sp_close(1);
                println!("PASS: native Wayland cursor requests are unavailable");
                return;
            };
            let (mut original_x, mut original_y) = (0, 0);
            let mut original_screen = null_mut();
            gdk_device_get_position(
                pointer,
                &mut original_screen,
                &mut original_x,
                &mut original_y,
            );
            assert!(!original_screen.is_null());
            let _restore = RestorePointer(pointer, original_screen, original_x, original_y);

            let w = &*lookup(1);
            let widget = w.window;
            let content = w.surface;
            let menu = gtk_menu_bar_new();
            let item = gtk_menu_item_new_with_label(c"Fixture Menu".as_ptr());
            gtk_menu_shell_append(menu.cast(), item);
            gtk_box_pack_start(w.box_.cast(), menu, 0, 0, 0);
            gtk_widget_show_all(menu);
            let window: *mut GtkWindow = widget.cast();
            gtk_window_move(window, 100, 100);
            gtk_window_present(window);
            let deadline = Instant::now() + Duration::from_secs(5);
            let (mut content_x, mut content_y) = (0, 0);
            while gtk_window_is_active(window) == 0
                || gtk_widget_translate_coordinates(
                    content,
                    widget,
                    0,
                    0,
                    &mut content_x,
                    &mut content_y,
                ) == 0
                || content_y < 2
            {
                g_main_context_iteration(null_mut(), 0);
                assert!(
                    Instant::now() < deadline,
                    "the private X11 window never became active with a native menu"
                );
                std::thread::sleep(Duration::from_millis(5));
            }
            let surface = gtk_widget_get_window(widget);
            let (mut origin_x, mut origin_y) = (0, 0);
            assert_ne!(
                gdk_window_get_origin(surface, &mut origin_x, &mut origin_y),
                0
            );
            let screen = gdk_window_get_screen(surface);
            gdk_device_warp(pointer, screen, 0, 0);
            gdk_display_sync(display);
            assert_eq!(
                sp_window_move_cursor(1, 24., 25.),
                0,
                "pointer began outside the window"
            );
            gdk_device_warp(pointer, screen, origin_x + 12, origin_y + content_y / 2);
            gdk_display_sync(display);
            assert_eq!(
                sp_window_move_cursor(1, 24., 25.),
                0,
                "pointer began over the native menu"
            );
            let (content_origin_x, content_origin_y) = (origin_x + content_x, origin_y + content_y);
            gdk_device_warp(
                pointer,
                screen,
                content_origin_x + 12,
                content_origin_y + 12,
            );
            gdk_display_sync(display);
            assert_eq!(sp_window_move_cursor(99, 24., 25.), 0);
            assert_eq!(sp_window_move_cursor(1, f64::NAN, 25.), 0);
            assert_eq!(sp_window_move_cursor(1, -1., 25.), 0);
            assert_eq!(
                sp_window_move_cursor(1, f64::from(gtk_widget_get_allocated_width(content)), 25.),
                0
            );
            assert_eq!(sp_window_move_cursor(1, 24., 25.), 1);
            assert_eq!(sp_cursor_position(&mut x, &mut y), 1);
            assert_eq!(
                (x, y),
                (
                    f64::from(content_origin_x + 24),
                    f64::from(content_origin_y + 25)
                )
            );
            sp_hide(1);
            assert_eq!(sp_window_move_cursor(1, 32., 30.), 0);
            sp_close(1);
            println!(
                "PASS: private X11 cursor read, content-relative move below the native menu, and bounds/focus rejection"
            );
        }
    }
}
