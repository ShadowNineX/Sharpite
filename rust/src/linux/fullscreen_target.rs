use super::*;

fn contains(rect: &GdkRectangle, x: i32, y: i32) -> bool {
    let (x, y) = (i64::from(x), i64::from(y));
    let (left, top) = (i64::from(rect.x), i64::from(rect.y));
    rect.width > 0
        && rect.height > 0
        && x >= left
        && y >= top
        && x < left + i64::from(rect.width)
        && y < top + i64::from(rect.height)
}

fn same_geometry(a: &GdkRectangle, b: &GdkRectangle) -> bool {
    (a.x, a.y, a.width, a.height) == (b.x, b.y, b.width, b.height)
}

fn select_monitor(geometries: &[GdkRectangle], x: i32, y: i32) -> Option<usize> {
    geometries
        .iter()
        .position(|geometry| contains(geometry, x, y))
}

/// Requests fullscreen on the monitor containing a GTK application-pixel point.
/// A successful result means GTK accepted the request for submission; the
/// compositor remains responsible for honoring the requested state.
#[no_mangle]
pub unsafe extern "C" fn sp_window_fullscreen_on_monitor(id: i32, x: i32, y: i32) -> i32 {
    let w = lookup(id);
    if w.is_null() || QUITTING != 0 || (*w).window.is_null() {
        return 0;
    }
    let widget = (*w).window;
    let display = gtk_widget_get_display(widget);
    let screen = gtk_widget_get_screen(widget);
    if display.is_null() || screen.is_null() {
        return 0;
    }
    let mut geometries = Vec::new();
    for i in 0..gdk_display_get_n_monitors(display) {
        let monitor = gdk_display_get_monitor(display, i);
        if monitor.is_null() {
            continue;
        }
        let mut geometry: GdkRectangle = std::mem::zeroed();
        gdk_monitor_get_geometry(monitor, &mut geometry);
        geometries.push(geometry);
    }
    let Some(selected) = select_monitor(&geometries, x, y) else {
        return 0;
    };
    let geometry = &geometries[selected];
    // GtkWindow's GTK 3 API takes a screen index, not a GdkMonitor.
    // Match the exact geometry instead of assuming both enumerations have
    // identical ordering. Identical mirrored outputs are indistinguishable
    // by a point, so the first matching screen index is selected.
    for index in 0..gdk_screen_get_n_monitors(screen) {
        let mut screen_geometry: GdkRectangle = std::mem::zeroed();
        gdk_screen_get_monitor_geometry(screen, index, &mut screen_geometry);
        if same_geometry(geometry, &screen_geometry) {
            gtk_window_fullscreen_on_monitor(widget.cast(), screen, index);
            return 1;
        }
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        ffi::c_char,
        time::{Duration, Instant},
    };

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

    #[test]
    fn monitor_containment_uses_half_open_application_coordinates() {
        let left = GdkRectangle {
            x: -1920,
            y: -200,
            width: 1920,
            height: 1080,
        };
        let right = GdkRectangle {
            x: 0,
            y: 0,
            width: 2560,
            height: 1440,
        };
        assert!(contains(&left, -1920, -200));
        assert!(contains(&left, -1, 879));
        assert!(!contains(&left, 0, 0));
        assert!(contains(&right, 0, 0));
        assert!(!contains(&right, 2560, 100));
        assert!(!contains(&right, 100, 1440));
        assert!(!contains(&GdkRectangle { width: 0, ..right }, 0, 0));
        assert!(!contains(
            &GdkRectangle {
                height: -1,
                ..right
            },
            0,
            0
        ));
        let extreme = GdkRectangle {
            x: i32::MAX - 2,
            y: i32::MIN,
            width: 10,
            height: 10,
        };
        assert!(contains(&extreme, i32::MAX, i32::MIN));
        assert!(!contains(&extreme, i32::MIN, i32::MAX));
        assert!(same_geometry(&right, &right));
        assert!(!same_geometry(&left, &right));
        assert_eq!(select_monitor(&[left, right], -1, 0), Some(0));
        assert_eq!(select_monitor(&[left, right], 0, 0), Some(1));
        assert_eq!(select_monitor(&[left, right], 2560, 0), None);
        assert_eq!(select_monitor(&[], 0, 0), None);
    }

    #[test]
    #[ignore = "requires an isolated graphical desktop with a window manager or compositor"]
    fn fullscreen_on_monitor_transitions_and_rejects_outside_points() {
        unsafe {
            assert_eq!(
                std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
                Ok("1")
            );
            assert_eq!(window::sp_chromium_mode(), 1);
            assert_eq!(window::sp_init(Some(event), Some(asset), Some(upload)), 1);
            assert_eq!(
                window::sp_create_window(
                    1,
                    c"Fullscreen fixture".as_ptr(),
                    320,
                    240,
                    c"about:blank".as_ptr(),
                    c"".as_ptr(),
                    0,
                    0,
                    c"".as_ptr(),
                    0
                ),
                1
            );
            let widget = (*lookup(1)).window;
            let display = gtk_widget_get_display(widget);
            let monitor = gdk_display_get_monitor(display, 0);
            assert!(!monitor.is_null());
            let mut geometry: GdkRectangle = std::mem::zeroed();
            gdk_monitor_get_geometry(monitor, &mut geometry);
            assert!(geometry.width > 0 && geometry.height > 0);
            let (x, y) = (
                geometry.x + geometry.width / 2,
                geometry.y + geometry.height / 2,
            );
            let state = || {
                let surface = gtk_widget_get_window(widget);
                !surface.is_null()
                    && gdk_window_get_state(surface) & GDK_WINDOW_STATE_FULLSCREEN != 0
            };
            let wait = |expected: bool| {
                let deadline = Instant::now() + Duration::from_secs(12);
                loop {
                    while g_main_context_iteration(null_mut(), 0) != 0 {}
                    if state() == expected {
                        break;
                    }
                    assert!(
                        Instant::now() < deadline,
                        "fullscreen state did not become {expected}"
                    );
                    std::thread::sleep(Duration::from_millis(10));
                }
            };
            assert_eq!(sp_window_fullscreen_on_monitor(1, i32::MIN, i32::MIN), 0);
            assert!(!state());
            assert_eq!(sp_window_fullscreen_on_monitor(1, x, y), 1);
            wait(true);
            assert_eq!(sp_window_fullscreen_on_monitor(1, i32::MIN, i32::MIN), 0);
            assert!(state());
            assert_eq!(
                window::sp_control(1, SP_FULLSCREEN, 0, 0, std::ptr::null()),
                1
            );
            wait(false);
            window::sp_close(1);
            let deadline = Instant::now() + Duration::from_secs(5);
            while !lookup(1).is_null() {
                g_main_context_iteration(null_mut(), 0);
                assert!(Instant::now() < deadline, "window did not close");
            }
            assert_eq!(sp_window_fullscreen_on_monitor(1, x, y), 0);
            println!("PASS: GTK fullscreen entered selected monitor and exited; invalid point and closed window rejected");
        }
    }

    #[test]
    #[ignore = "requires an isolated graphical desktop with two distinct outputs"]
    fn fullscreen_on_noncurrent_monitor() {
        unsafe {
            assert_eq!(
                std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
                Ok("1")
            );
            assert_eq!(window::sp_chromium_mode(), 1);
            assert_eq!(window::sp_init(Some(event), Some(asset), Some(upload)), 1);
            assert_eq!(
                window::sp_create_window(
                    1,
                    c"Fullscreen multi-output fixture".as_ptr(),
                    320,
                    240,
                    c"about:blank".as_ptr(),
                    c"".as_ptr(),
                    0,
                    0,
                    c"".as_ptr(),
                    0
                ),
                1
            );
            let widget = (*lookup(1)).window;
            let display = gtk_widget_get_display(widget);
            let surface = gtk_widget_get_window(widget);
            assert!(!surface.is_null());
            let current = gdk_display_get_monitor_at_window(display, surface);
            assert!(!current.is_null());
            let mut selected = None;
            for i in 0..gdk_display_get_n_monitors(display) {
                let target = gdk_display_get_monitor(display, i);
                if target.is_null() || target == current {
                    continue;
                }
                let mut geometry: GdkRectangle = std::mem::zeroed();
                gdk_monitor_get_geometry(target, &mut geometry);
                if geometry.width > 0 && geometry.height > 0 {
                    selected = Some((target, geometry));
                    break;
                }
            }
            let (target, geometry) =
                selected.expect("private compositor did not expose a distinct second output");
            let (x, y) = (
                geometry.x + geometry.width / 2,
                geometry.y + geometry.height / 2,
            );
            assert_eq!(sp_window_fullscreen_on_monitor(1, x, y), 1);
            let deadline = Instant::now() + Duration::from_secs(12);
            loop {
                while g_main_context_iteration(null_mut(), 0) != 0 {}
                let fullscreen = gdk_window_get_state(surface) & GDK_WINDOW_STATE_FULLSCREEN != 0;
                if fullscreen && gdk_display_get_monitor_at_window(display, surface) == target {
                    break;
                }
                assert!(
                    Instant::now() < deadline,
                    "fullscreen did not move to the requested output"
                );
                std::thread::sleep(Duration::from_millis(10));
            }
            assert_eq!(
                window::sp_control(1, SP_FULLSCREEN, 0, 0, std::ptr::null()),
                1
            );
            let deadline = Instant::now() + Duration::from_secs(12);
            while gdk_window_get_state(surface) & GDK_WINDOW_STATE_FULLSCREEN != 0 {
                g_main_context_iteration(null_mut(), 0);
                assert!(Instant::now() < deadline, "fullscreen did not exit");
            }
            window::sp_close(1);
            println!("PASS: GTK fullscreen entered a different monitor and exited");
        }
    }
}
