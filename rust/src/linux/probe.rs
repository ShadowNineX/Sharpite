//! Main-thread Wayland GTK adapter probe, without a Chromium process.
use super::window::*;
use super::*;
use std::ffi::{c_char, c_void, CStr, CString};
use std::ptr::null;

static mut INPUT_LOG: Vec<(i32, String)> = Vec::new();

unsafe extern "C" fn record(id: i32, kind: i32, value: *const c_char, _: *const c_char) -> i32 {
    if kind == SP_CHROMIUM_INPUT && !value.is_null() {
        (&mut *(&raw mut INPUT_LOG))
            .push((id, CStr::from_ptr(value).to_string_lossy().into_owned()));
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
unsafe extern "C" fn reject_upload(
    _: i32,
    _: *const c_char,
    _: *mut c_void,
    _: sp_read_body_fn,
) -> i32 {
    0
}

unsafe fn button(widget: *mut GtkWidget, kind: GdkEventType, time: u32) {
    let event = gdk_event_new(kind);
    (*event).button.window = g_object_ref(gtk_widget_get_window(widget).cast()).cast();
    (*event).button.button = 1;
    (*event).button.x = 8.0;
    (*event).button.y = 10.0;
    (*event).button.time = time;
    let seat = gdk_display_get_default_seat(gtk_widget_get_display(widget));
    if !seat.is_null() {
        let pointer = gdk_seat_get_pointer(seat);
        if !pointer.is_null() {
            gdk_event_set_device(event, pointer);
        }
    }
    assert_ne!(gtk_widget_event(widget, event), 0);
    gdk_event_free(event);
}

unsafe fn check_input(w: *mut SharpiteWindow) {
    (&mut *(&raw mut INPUT_LOG)).clear();
    button((*w).surface, GDK_BUTTON_PRESS, 1000);
    button((*w).surface, GDK_BUTTON_RELEASE, 1010);
    button((*w).surface, GDK_BUTTON_PRESS, 1020);
    button((*w).surface, GDK_2BUTTON_PRESS, 1020);
    button((*w).surface, GDK_BUTTON_RELEASE, 1030);
    let expected = [
        "2 8 10 0 0 1",
        "3 8 10 0 0 1",
        "2 8 10 0 0 2",
        "3 8 10 0 0 2",
    ];
    let log = &*(&raw const INPUT_LOG);
    assert_eq!(log.len(), expected.len());
    for (entry, expected) in log.iter().zip(expected) {
        assert_eq!(entry.0, 1);
        assert_eq!(entry.1, expected);
    }
    let text = "你好 🦊".repeat(2048);
    let input = CString::new(text.as_bytes()).unwrap();
    g_signal_emit_by_name(
        (*w).input.cast(),
        b"commit\0".as_ptr().cast(),
        input.as_ptr(),
    );
    let log = &*(&raw const INPUT_LOG);
    assert_eq!(log.len(), 5);
    assert_eq!(log[4].0, 1);
    assert_eq!(log[4].1, format!("10 {text}"));
}

unsafe fn check_drawing(w: *mut SharpiteWindow) {
    let scale = sp_chromium_scale(1);
    println!("Wayland compositor scale: {scale}");
    assert!(scale >= 1);
    let side = 4 * scale;
    let mut pixels = vec![0xff224466u32; (side * side) as usize];
    assert_ne!(
        sp_chromium_paint(
            1,
            side,
            side,
            0,
            0,
            side,
            side,
            pixels.as_ptr().cast(),
            side * side * 4
        ),
        0
    );
    pixels[..(scale * scale) as usize].fill(0xff11ff22);
    assert_ne!(
        sp_chromium_paint(
            1,
            side,
            side,
            scale,
            scale,
            scale,
            scale,
            pixels.as_ptr().cast(),
            scale * scale * 4
        ),
        0
    );
    assert_eq!(
        sp_chromium_paint(1, side, side, side, 0, 1, 1, pixels.as_ptr().cast(), 4),
        0
    );
    assert_eq!(
        sp_chromium_paint(1, side, side, 0, 0, 1, 1, pixels.as_ptr().cast(), 3),
        0
    );
    assert_eq!(
        sp_chromium_paint(1, i32::MAX, i32::MAX, 0, 0, 1, 1, pixels.as_ptr().cast(), 4),
        0
    );
    let target = cairo_image_surface_create(CAIRO_FORMAT_ARGB32, side, side);
    cairo_surface_set_device_scale(target, scale.into(), scale.into());
    let cr = cairo_create(target);
    gtk_widget_draw((*w).surface, cr);
    cairo_surface_flush(target);
    let actual = cairo_image_surface_get_data(target).cast::<u32>();
    assert_eq!(*actual, 0xff224466);
    assert_eq!(*actual.add((scale * side + scale) as usize), 0xff11ff22);
    cairo_destroy(cr);
    cairo_surface_destroy(target);
}

pub(super) unsafe fn run() {
    assert!(std::env::var_os("DISPLAY").is_none());
    assert_ne!(sp_chromium_mode(), 0);
    assert_ne!(sp_init(Some(record), Some(asset), Some(reject_upload)), 0);
    assert_ne!(sp_chromium_wayland(), 0);
    assert_eq!(sp_hotkey(1, 2 | 4, b"F8\0".as_ptr().cast()), 0);
    assert_eq!(
        sp_tray(
            b"Test\0".as_ptr().cast(),
            b"\0".as_ptr().cast(),
            b"Open\nQuit\0".as_ptr().cast()
        ),
        SP_TRAY_PENDING
    );
    assert_ne!(
        sp_create_window(
            1,
            b"Wayland\0".as_ptr().cast(),
            320,
            180,
            b"about:blank\0".as_ptr().cast(),
            b"\0".as_ptr().cast(),
            0,
            0,
            b"\0".as_ptr().cast(),
            SP_THEME_SYSTEM
        ),
        0
    );
    let w = lookup(1);
    assert!(!w.is_null() && !(*w).input.is_null());
    let (mut width, mut height) = (0, 0);
    assert_eq!(sp_chromium_parent(1, &mut width, &mut height), 1);
    assert!(width > 0 && height > 0);
    assert_ne!(sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_SYSTEM, null()), 0);
    assert_eq!(sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_DARK, null()), 0);
    let gtk_window = (*w).window.cast();
    let focused = gtk_window_has_toplevel_focus(gtk_window);
    assert_eq!(gtk_window_get_urgency_hint(gtk_window), 0);
    for (mode, urgent) in [(1, 1), (0, 0), (2, 1), (0, 0)] {
        assert_eq!(sp_extra(1, SP_FLASH, mode, null()), 1);
        assert_eq!(gtk_window_get_urgency_hint(gtk_window), urgent);
        assert_eq!(gtk_window_has_toplevel_focus(gtk_window), focused);
    }
    println!("PASS: GTK attention sets and clears urgency without changing focus");
    check_drawing(w);
    check_input(w);
    assert_eq!(sp_extra(1, SP_FOCUSABLE, 0, null()), 0);
    assert_eq!(sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 1, null()), 0);
    assert_eq!(sp_control(1, SP_DECORATIONS, 0, 0, null()), 1);
    for ignore in [0, 1, 0] {
        assert_eq!(sp_extra(1, SP_IGNORE_CURSOR_EVENTS, ignore, null()), 1);
        // Allow a frame and surface commit between the two input regions.
        let deadline = std::time::Instant::now() + std::time::Duration::from_millis(150);
        while std::time::Instant::now() < deadline {
            g_main_context_iteration(null_mut(), 0);
            std::thread::sleep(std::time::Duration::from_millis(1));
        }
        gdk_display_sync(gtk_widget_get_display((*w).window));
    }
    sp_quit();
    println!("PASS: native Wayland GTK painting, input regions, decorations and tray fallback");
}
