use super::*;

const MAX_RECTANGLES: usize = 1024;

#[no_mangle]
pub unsafe extern "C" fn sp_linux_set_window_shape(
    id: i32,
    coordinates: *const i32,
    count: usize,
) -> i32 {
    let w = lookup(id);
    if w.is_null() || count > MAX_RECTANGLES || (count != 0 && coordinates.is_null()) {
        return 0;
    }
    let widget = (*w).window;
    let window = gtk_widget_get_window(widget);
    if window.is_null() || gdk_window_is_destroyed(window) != 0 {
        return 0;
    }
    let display = gtk_widget_get_display(widget);
    if g_type_check_instance_is_a(display.cast(), gdk_x11_display_get_type()) == 0
        || gdk_display_supports_shapes(display) == 0
        || (count != 0 && gtk_window_get_decorated(widget.cast()) != 0)
    {
        return 0;
    }

    if count == 0 {
        gtk_widget_shape_combine_region(widget, null_mut());
        gtk_widget_queue_draw(widget);
        return 1;
    }

    // GDK scales the logical coordinates before sending X Shape rectangles.
    let limit = i32::from(i16::MAX) / gdk_window_get_scale_factor(window).max(1);
    let mut rectangles = Vec::with_capacity(count);
    for rectangle in std::slice::from_raw_parts(coordinates, count * 4).chunks_exact(4) {
        let [x, y, width, height] = *rectangle else {
            return 0;
        };
        if x < 0 || y < 0 || width <= 0 || height <= 0 || width > limit - x || height > limit - y {
            return 0;
        }
        rectangles.push(cairo_rectangle_int_t {
            x,
            y,
            width,
            height,
        });
    }
    let region = cairo_region_create_rectangles(rectangles.as_ptr(), count as i32);
    let accepted = cairo_region_status(region) == CAIRO_STATUS_SUCCESS;
    if accepted {
        // X11 clips effective input to the bounding shape, including when a
        // separate empty input region is active for IgnoreCursorEvents.
        gtk_widget_shape_combine_region(widget, region);
        gtk_widget_queue_draw(widget);
    }
    cairo_region_destroy(region);
    accepted as i32
}

#[cfg(test)]
mod tests {
    use super::*;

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

    unsafe fn open(id: i32, borderless: i32) -> *mut GdkWindow {
        assert_eq!(
            super::super::window::sp_create_window(
                id,
                c"GTK shape fixture".as_ptr(),
                300,
                240,
                c"about:blank".as_ptr(),
                std::ptr::null(),
                0,
                borderless,
                c"".as_ptr(),
                0,
            ),
            1
        );
        super::super::window::sp_show(id);
        gtk_widget_get_window((*lookup(id)).window)
    }

    unsafe fn wait_for(condition: impl Fn() -> bool) {
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(3);
        while !condition() {
            assert!(
                std::time::Instant::now() < deadline,
                "GTK did not apply the window change"
            );
            g_main_context_iteration(null_mut(), 0);
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
    }

    #[test]
    #[ignore = "requires an isolated X11 or Wayland desktop"]
    fn gtk3_window_shape_updates_bounding_region_and_preserves_input_policy() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        unsafe {
            // The shape belongs to the GTK shell and needs no renderer process.
            assert_eq!(super::super::window::sp_chromium_mode(), 1);
            assert_eq!(
                super::super::window::sp_init(Some(event), Some(asset), Some(upload)),
                1
            );
            let window = open(1, 1);
            let peer = open(2, 0);
            let shape = [0, 0, 90, 40, 0, 40, 30, 60];
            let status = sp_linux_set_window_shape(1, shape.as_ptr(), 2);
            let display = gdk_window_get_display(window);
            if g_type_check_instance_is_a(display.cast(), gdk_x11_display_get_type()) == 0 {
                assert_eq!(status, 0);
                assert_eq!(gdk_window_is_shaped(window), 0);
                println!("PASS: GTK3 Wayland rejected a binary bounding shape");
            } else {
                assert_eq!(status, 1);
                check_x11(display, window, peer, &shape);
            }
            super::super::window::sp_close(1);
            super::super::window::sp_close(2);
            wait_for(|| lookup(1).is_null() && lookup(2).is_null());
            assert_eq!(sp_linux_set_window_shape(1, std::ptr::null(), 0), 0);
        }
    }

    unsafe fn check_x11(
        display: *mut GdkDisplay,
        window: *mut GdkWindow,
        peer: *mut GdkWindow,
        shape: &[i32],
    ) {
        type GetRectangles =
            unsafe extern "C" fn(*mut Display, XID, i32, *mut i32, *mut i32) -> *mut XRectangle;
        // The test observes the server's shape independently of GTK's cached state.
        let library = libc::dlopen(c"libXext.so.6".as_ptr(), libc::RTLD_LOCAL | libc::RTLD_NOW);
        assert!(!library.is_null());
        let symbol = libc::dlsym(library, c"XShapeGetRectangles".as_ptr());
        assert!(!symbol.is_null());
        let get_rectangles: GetRectangles = std::mem::transmute(symbol);
        let native_display = gdk_x11_display_get_xdisplay(display);
        let read = |target, kind| {
            let mut count = 0;
            let mut order = 0;
            let data = get_rectangles(
                native_display,
                gdk_x11_window_get_xid(target),
                kind,
                &mut count,
                &mut order,
            );
            let rectangles: Vec<[i32; 4]> = if count == 0 {
                Vec::new()
            } else {
                assert!(!data.is_null());
                std::slice::from_raw_parts(data, count as usize)
                    .iter()
                    .map(|r| [r.x.into(), r.y.into(), r.width.into(), r.height.into()])
                    .collect()
            };
            if !data.is_null() {
                XFree(data.cast());
            }
            rectangles
        };
        const BOUNDING: i32 = 0;
        const INPUT: i32 = 2;
        let scale = gdk_window_get_scale_factor(window);
        let expected = shape
            .chunks_exact(4)
            .map(|r| [r[0] * scale, r[1] * scale, r[2] * scale, r[3] * scale])
            .collect::<Vec<_>>();
        let peer_shape = read(peer, BOUNDING);
        wait_for(|| read(window, BOUNDING) == expected);
        let width = gdk_window_get_width(window);
        gtk_window_resize((*lookup(1)).window.cast(), width + 60, 260);
        wait_for(|| gdk_window_get_width(window) == width + 60);
        assert_eq!(read(window, BOUNDING), expected);
        let invalid = [i32::MAX, 0, 1, 1];
        assert_eq!(sp_linux_set_window_shape(1, invalid.as_ptr(), 1), 0);
        assert_eq!(sp_linux_set_window_shape(2, shape.as_ptr(), 2), 0);
        assert_eq!(read(window, BOUNDING), expected);
        assert_eq!(
            super::super::window::sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 1, std::ptr::null()),
            1
        );
        assert!(read(window, INPUT).is_empty());
        assert_eq!(read(window, BOUNDING), expected);
        assert_eq!(
            super::super::window::sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 0, std::ptr::null()),
            1
        );
        assert!(!read(window, INPUT).is_empty());
        let replacement = [2, 3, 32, 60];
        assert_eq!(sp_linux_set_window_shape(1, replacement.as_ptr(), 1), 1);
        wait_for(|| read(window, BOUNDING) == [replacement.map(|value| value * scale)]);
        assert_eq!(sp_linux_set_window_shape(1, std::ptr::null(), 0), 1);
        wait_for(|| {
            read(window, BOUNDING)
                .first()
                .is_some_and(|r| r[2] == gdk_window_get_width(window) * scale)
        });
        assert_eq!(gdk_window_is_shaped(window), 0);
        assert_eq!(read(peer, BOUNDING), peer_shape);
        libc::dlclose(library);
        println!("PASS: GTK3 X11 applied, replaced and cleared the native bounding shape at scale {scale}; peer and input policy were independent");
    }
}
