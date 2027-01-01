use super::*;
use std::ffi::c_void;
use std::ptr::{null, null_mut};

#[path = "caption.rs"]
mod caption;

#[path = "cursor.rs"]
mod cursor;

#[path = "input_enabled.rs"]
mod input_enabled;

#[path = "private_sessions.rs"]
mod private_sessions;

#[path = "status_notifier.rs"]
mod status_notifier;

#[path = "window_order.rs"]
mod window_order;

#[cfg(test)]
#[path = "window_menu_fixture.rs"]
mod window_menu_fixture;

#[cfg(test)]
#[path = "renderer_recovery_fixture.rs"]
mod renderer_recovery_fixture;

#[cfg(all(feature = "linux-webdriver-test", debug_assertions))]
#[path = "webdriver.rs"]
mod webdriver;

#[no_mangle]
pub unsafe extern "C" fn sp_chromium_mode() -> i32 {
    if matches!(EVENTS, Some(_)) {
        return 0;
    }
    CHROMIUM = 1;
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_supports_upload() -> i32 {
    matches!(REQUEST_BODY, Some(_)) as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_run() {
    gtk_main();
}

unsafe extern "C" fn quit_cb(_: gpointer) -> gboolean {
    super::about::shutdown();
    clear_hotkeys();
    clear_portal_hotkeys();
    super::launcher::shutdown();
    PORTAL_HOTKEYS_SELECTED = 0;
    if !WINDOWS.is_null() {
        let values = g_hash_table_get_values(WINDOWS);
        let mut current = values;
        let mut widgets = Vec::new();
        while !current.is_null() {
            let window = (*current).data as *mut SharpiteWindow;
            widgets.push(g_object_ref((*window).window.cast()) as *mut GtkWidget);
            current = (*current).next;
        }
        g_list_free(values);
        for widget in widgets {
            gtk_widget_destroy(widget);
            g_object_unref(widget.cast());
        }
    }
    if !TRAY.is_null() {
        g_object_unref(TRAY.cast());
        TRAY = null_mut();
    }
    TRAY_ACTIVATION = false;
    status_notifier::shutdown();
    app_icon::cleanup();
    if !APP_ICON.is_null() {
        g_object_unref(APP_ICON.cast());
        APP_ICON = null_mut();
    }
    if gtk_main_level() != 0 {
        gtk_main_quit();
    }
    EVENTS = None;
    ASSETS = None;
    ASSET_REQUEST = None;
    private_sessions::clear();
    if !RESOURCE_SCHEMES.is_null() {
        g_strfreev(RESOURCE_SCHEMES);
        RESOURCE_SCHEMES = null_mut();
    }
    0
}

#[no_mangle]
pub unsafe extern "C" fn sp_quit() {
    if QUITTING != 0 {
        return;
    }
    QUITTING = 1;
    g_idle_add(Some(quit_cb), null_mut());
}

#[no_mangle]
pub unsafe extern "C" fn sp_show(id: i32) {
    let w = lookup(id);
    if !w.is_null() {
        let widget = g_object_ref((*w).window.cast()) as *mut GtkWidget;
        gtk_widget_show_all(widget);
        if lookup(id) == w && (*w).window == widget {
            gtk_window_present(widget.cast());
        }
        g_object_unref(widget.cast());
    }
}

#[cfg(test)]
mod workspace_tests {
    use super::*;
    use std::{
        ffi::{c_char, c_ulong, CStr},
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
    #[ignore = "requires an isolated X11 desktop"]
    fn x11_tray_tooltip_preserves_the_native_icon_and_menu() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        unsafe {
            assert_eq!(sp_chromium_mode(), 1);
            assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
            assert_ne!(
                g_type_check_instance_is_a(
                    gdk_display_get_default().cast(),
                    gdk_x11_display_get_type()
                ),
                0
            );
            assert_eq!(sp_tray_tooltip(c"Unused".as_ptr()), 0);
            assert_ne!(
                sp_tray(c"Initial".as_ptr(), c"".as_ptr(), c"Close".as_ptr()),
                SP_TRAY_UNAVAILABLE
            );
            let (icon, menu) = (TRAY, TRAY_MENU);
            assert_eq!(sp_tray_tooltip(c"Updated tray text".as_ptr()), 1);
            assert!(TRAY == icon && TRAY_MENU == menu);
            let text = gtk_status_icon_get_tooltip_text(icon);
            assert!(!text.is_null());
            assert_eq!(CStr::from_ptr(text), c"Updated tray text");
            g_free(text.cast());
            assert_eq!(sp_tray_tooltip(c"".as_ptr()), 1);
            assert!(gtk_status_icon_get_tooltip_text(icon).is_null());
            sp_quit();
            let deadline = Instant::now() + Duration::from_secs(2);
            while !TRAY.is_null() && Instant::now() < deadline {
                g_main_context_iteration(null_mut(), 0);
            }
            assert!(TRAY.is_null());
        }
    }

    unsafe fn cardinal(display: *mut Display, xid: Window, name: &CStr) -> Option<u32> {
        let field = XInternAtom(display, name.as_ptr(), 0);
        let cardinal = XInternAtom(display, c"CARDINAL".as_ptr(), 0);
        let (mut value_type, mut bits, mut len, mut after, mut ptr) = (0, 0, 0, 0, null_mut());
        let status = XGetWindowProperty(
            display,
            xid,
            field,
            0,
            1,
            0,
            cardinal,
            &mut value_type,
            &mut bits,
            &mut len,
            &mut after,
            &mut ptr,
        );
        let value = if status == 0
            && value_type == cardinal
            && bits == 32
            && len == 1
            && after == 0
            && !ptr.is_null()
        {
            // Xlib represents 32-bit properties in a native unsigned long array.
            Some(*ptr.cast::<c_ulong>() as u32)
        } else {
            None
        };
        if !ptr.is_null() {
            XFree(ptr.cast());
        }
        value
    }

    unsafe fn skips_taskbar(display: *mut Display, xid: Window) -> bool {
        let state = XInternAtom(display, c"_NET_WM_STATE".as_ptr(), 0);
        let atom = XInternAtom(display, c"ATOM".as_ptr(), 0);
        let skip = XInternAtom(display, c"_NET_WM_STATE_SKIP_TASKBAR".as_ptr(), 0);
        let (mut value_type, mut bits, mut len, mut after, mut ptr) = (0, 0, 0, 0, null_mut());
        let status = XGetWindowProperty(
            display,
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
            &mut ptr,
        );
        let found = status == 0
            && value_type == atom
            && bits == 32
            && after == 0
            && !ptr.is_null()
            && std::slice::from_raw_parts(ptr.cast::<c_ulong>(), len as usize).contains(&skip);
        if !ptr.is_null() {
            XFree(ptr.cast());
        }
        found
    }

    fn wait_for(description: &str, observed: impl Fn() -> bool) {
        let deadline = Instant::now() + Duration::from_secs(8);
        loop {
            unsafe { g_main_context_iteration(null_mut(), 0) };
            if observed() {
                return;
            }
            assert!(Instant::now() < deadline, "Expected {description}");
            std::thread::sleep(Duration::from_millis(10));
        }
    }

    #[test]
    #[ignore = "requires a private graphical Linux session"]
    fn window_background_paints_independent_native_windows() {
        unsafe {
            assert_eq!(sp_chromium_mode(), 1);
            assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
            for (id, transparent) in [(1, 1), (2, 0)] {
                assert_eq!(
                    sp_create_window(
                        id,
                        c"Background fixture".as_ptr(),
                        160,
                        120,
                        c"about:blank".as_ptr(),
                        c"".as_ptr(),
                        transparent,
                        0,
                        c"".as_ptr(),
                        0
                    ),
                    1
                );
            }
            let first = (*lookup(1)).window;
            let second = (*lookup(2)).window;
            assert_eq!(gtk_widget_get_app_paintable(first), 1);
            assert_eq!(gtk_widget_get_app_paintable(second), 0);
            assert!(g_object_get_data(first.cast(), WINDOW_BACKGROUND.as_ptr().cast()).is_null());
            assert!(g_object_get_data(second.cast(), WINDOW_BACKGROUND.as_ptr().cast()).is_null());
            assert_eq!(sp_window_set_background_color(1, 0x11, 0x22, 0x33, 255), 1);
            assert_eq!(sp_window_set_background_color(2, 0xaa, 0xbb, 0xcc, 255), 1);
            let color = |widget: *mut GtkWidget| {
                let c = g_object_get_data(widget.cast(), WINDOW_BACKGROUND.as_ptr().cast())
                    as *const GdkRGBA;
                assert!(!c.is_null());
                ((*c).red, (*c).green, (*c).blue, (*c).alpha)
            };
            assert_eq!(
                color(first),
                (17.0 / 255.0, 34.0 / 255.0, 51.0 / 255.0, 1.0)
            );
            assert_eq!(
                color(second),
                (170.0 / 255.0, 187.0 / 255.0, 204.0 / 255.0, 1.0)
            );
            assert_eq!(sp_window_set_background_color(2, 1, 2, 3, 0), 0);
            assert_eq!(
                color(second),
                (170.0 / 255.0, 187.0 / 255.0, 204.0 / 255.0, 1.0)
            );
            let rgba = gdk_screen_get_rgba_visual(gtk_widget_get_screen(first));
            if !rgba.is_null() && gtk_widget_get_visual(first) == rgba {
                println!("GTK fixture: RGBA visual available; verifying nonopaque native paint");
                assert_eq!(sp_window_set_background_color(1, 0x22, 0x44, 0x66, 128), 1);
                let image = cairo_image_surface_create(CAIRO_FORMAT_ARGB32, 1, 1);
                let context = cairo_create(image);
                assert_eq!(clear_window(first, context, null_mut()), 0);
                cairo_surface_flush(image);
                let pixel = *(cairo_image_surface_get_data(image) as *const u32);
                assert_eq!(pixel, 0x80112233);
                cairo_destroy(context);
                cairo_surface_destroy(image);
                // Expose the top-level paint by hiding this fixture's child, then
                // ask GTK to draw the realized window through its normal signal.
                gtk_widget_hide((*lookup(1)).box_);
                while g_main_context_iteration(null_mut(), 0) != 0 {}
                let width = gtk_widget_get_allocated_width(first);
                let height = gtk_widget_get_allocated_height(first);
                let image = cairo_image_surface_create(CAIRO_FORMAT_ARGB32, width, height);
                let context = cairo_create(image);
                gtk_widget_draw(first, context);
                cairo_surface_flush(image);
                let stride = cairo_image_surface_get_stride(image) as usize;
                let data = cairo_image_surface_get_data(image);
                let pixel = *(data.add((height as usize / 2) * stride + (width as usize / 2) * 4)
                    as *const u32);
                assert_eq!(pixel, 0x80112233);
                cairo_destroy(context);
                cairo_surface_destroy(image);
            } else {
                println!("GTK fixture: RGBA visual unavailable; verifying nonopaque rejection");
                assert_eq!(sp_window_set_background_color(1, 1, 2, 3, 128), 0);
            }
            assert_eq!(gtk_widget_get_opacity(first), 1.0);
            assert_eq!(gtk_widget_get_opacity(second), 1.0);
            assert_eq!(gtk_widget_get_opacity((*lookup(1)).surface), 1.0);
            assert_eq!(gtk_widget_get_opacity((*lookup(2)).surface), 1.0);
            sp_close(1);
            wait_for("the first GTK window to close", || lookup(1).is_null());
            assert_eq!(sp_window_set_background_color(1, 1, 2, 3, 255), 0);
            assert_eq!(
                color(second),
                (170.0 / 255.0, 187.0 / 255.0, 204.0 / 255.0, 1.0)
            );
            sp_close(2);
            wait_for("the second GTK window to close", || lookup(2).is_null());
            println!("PASS: GTK window backgrounds, isolated state, native paint, and closed-window rejection");
        }
    }

    #[test]
    #[ignore = "requires a private X11 display with an EWMH window manager"]
    fn workspace_hint_tracks_openbox_desktop() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_X11_WORKSPACES").as_deref(),
            Ok("1")
        );
        unsafe {
            // Exercise the real GTK shell without starting a browser process.
            assert_eq!(sp_chromium_mode(), 1);
            assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
            let d = gdk_x11_display_get_xdisplay(gdk_display_get_default());
            let root = XDefaultRootWindow(d);
            wait_for("the window manager to advertise multiple desktops", || {
                cardinal(d, root, c"_NET_NUMBER_OF_DESKTOPS").is_some_and(|count| count >= 2)
            });
            assert_eq!(
                sp_create_window(
                    1,
                    c"Workspace test".as_ptr(),
                    360,
                    180,
                    c"about:blank".as_ptr(),
                    c"".as_ptr(),
                    0,
                    0,
                    c"".as_ptr(),
                    0
                ),
                1
            );
            let window = gtk_widget_get_window((*lookup(1)).window);
            assert!(!window.is_null());
            let xid = gdk_x11_window_get_xid(window);
            let desktop = || cardinal(d, xid, c"_NET_WM_DESKTOP");
            let current = || cardinal(d, root, c"_NET_CURRENT_DESKTOP");
            let on_current = || current().is_some_and(|expected| desktop() == Some(expected));
            wait_for("the new window to be on the current desktop", on_current);
            assert_eq!(sp_extra(1, SP_VISIBLE_ON_ALL_WORKSPACES, 2, null()), 0);
            assert_eq!(sp_extra(1, SP_VISIBLE_ON_ALL_WORKSPACES, 1, null()), 1);
            wait_for("the window to report all desktops (0xffffffff)", || {
                desktop() == Some(u32::MAX)
            });
            assert_eq!(sp_extra(1, SP_VISIBLE_ON_ALL_WORKSPACES, 0, null()), 1);
            wait_for("the window to leave all-desktop mode", on_current);
            assert!(!skips_taskbar(d, xid));
            assert_eq!(sp_extra(1, SP_TASKBAR_VISIBILITY, 2, null()), 0);
            assert_eq!(sp_extra(1, SP_TASKBAR_VISIBILITY, 0, null()), 1);
            wait_for(
                "Openbox to mark the window as skipped in the taskbar",
                || skips_taskbar(d, xid),
            );
            assert_eq!(sp_extra(1, SP_TASKBAR_VISIBILITY, 1, null()), 1);
            wait_for("Openbox to clear the taskbar skip flag", || {
                !skips_taskbar(d, xid)
            });
            sp_close(1);
            println!("PASS: Openbox moved the GTK window onto all X11 workspaces and back");
            println!("PASS: Openbox applied and cleared the GTK taskbar skip hint");
        }
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_hide(id: i32) {
    let w = lookup(id);
    if !w.is_null() {
        gtk_widget_hide((*w).window);
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_close(id: i32) {
    let w = lookup(id);
    if !w.is_null() {
        gtk_window_close((*w).window.cast());
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_reload(id: i32) {
    let w = lookup(id);
    if !w.is_null() && !(*w).view.is_null() {
        webkit_web_view_reload((*w).view);
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_action(id: i32, action: i32) {
    let w = lookup(id);
    if w.is_null() || QUITTING != 0 {
        return;
    }
    let window: *mut GtkWindow = (*w).window.cast::<c_void>().cast();
    match action {
        SP_DRAG => {
            let surface = gtk_widget_get_window((*w).window);
            let display = gtk_widget_get_display((*w).window);
            let seat = gdk_display_get_default_seat(display);
            let pointer = if seat.is_null() {
                null_mut()
            } else {
                gdk_seat_get_pointer(seat)
            };
            if surface.is_null() || pointer.is_null() {
                return;
            }
            let under = gdk_device_get_window_at_position(pointer, null_mut(), null_mut());
            if under.is_null() || gdk_window_get_toplevel(under) != surface {
                return;
            }
            let mut state: GdkModifierType = 0;
            gdk_device_get_state(pointer, surface, null_mut(), &mut state);
            if state & GDK_BUTTON1_MASK == 0 {
                return;
            }
            let (mut x, mut y) = (0, 0);
            gdk_device_get_position(pointer, null_mut(), &mut x, &mut y);
            gtk_window_begin_move_drag(window, 1, x, y, gtk_get_current_event_time());
        }
        SP_MINIMIZE => gtk_window_iconify(window),
        SP_MAXIMIZE => gtk_window_maximize(window),
        SP_RESTORE => {
            gtk_window_deiconify(window);
            gtk_window_unmaximize(window);
        }
        SP_TOGGLE_MAXIMIZE => {
            if gtk_window_is_maximized(window) != 0 {
                gtk_window_unmaximize(window);
            } else {
                gtk_window_maximize(window);
            }
        }
        _ => {}
    }
}

unsafe fn permitted(w: *mut SharpiteWindow, uri: *const std::ffi::c_char) -> bool {
    if uri.is_null() {
        return false;
    }
    let uri = std::ffi::CStr::from_ptr(uri).to_bytes();
    if (*w).origin.is_null() {
        if uri.starts_with(b"sharpite://localhost/") {
            return true;
        }
        let mut name = RESOURCE_SCHEMES;
        while !name.is_null() && !(*name).is_null() {
            let scheme = std::ffi::CStr::from_ptr(*name).to_bytes();
            if uri.starts_with(scheme) && uri[scheme.len()..].starts_with(b"://localhost/") {
                return true;
            }
            name = name.add(1);
        }
        return false;
    }
    let origin = std::ffi::CStr::from_ptr((*w).origin).to_bytes();
    uri.starts_with(origin)
        && (uri.len() == origin.len() || matches!(uri[origin.len()], b'/' | b'?' | b'#'))
}

fn media_permission_kind(audio: bool, video: bool, display: bool) -> Option<&'static [u8]> {
    match (audio, video, display) {
        (true, false, false) => Some(b"microphone\0"),
        (false, true, false) => Some(b"camera\0"),
        (true, true, false) => Some(b"camera+microphone\0"),
        _ => None,
    }
}

// Managed decisions are not WebKit permission enum values.
fn media_permission_decision(result: i32) -> Option<bool> {
    match result {
        0 => None,
        1 => Some(true),
        _ => Some(false),
    }
}

unsafe extern "C" fn permission_request(
    view: *mut WebKitWebView,
    request: *mut WebKitPermissionRequest,
    data: gpointer,
) -> gboolean {
    if g_type_check_instance_is_a(
        request.cast(),
        webkit_user_media_permission_request_get_type(),
    ) == 0
    {
        return 0;
    }
    let media: *mut WebKitUserMediaPermissionRequest = request.cast();
    let kind = media_permission_kind(
        webkit_user_media_permission_is_for_audio_device(media) != 0,
        webkit_user_media_permission_is_for_video_device(media) != 0,
        webkit_user_media_permission_is_for_display_device(media) != 0,
    );
    let w = data as *mut SharpiteWindow;
    let uri = webkit_web_view_get_uri(view);
    if kind.is_none() || QUITTING != 0 || (*w).privileged == 0 || !permitted(w, uri) {
        webkit_permission_request_deny(request);
        return 1;
    }
    let id = (*w).id;
    // The managed callback can reenter the event loop and close or navigate the window.
    let source = g_strdup(uri);
    g_object_ref(request.cast());
    g_object_ref(view.cast());
    let result = emit(id, SP_PERMISSION, kind.unwrap().as_ptr().cast(), source);
    let current = webkit_web_view_get_uri(view);
    let still_valid = lookup(id) == w
        && QUITTING == 0
        && (*w).view == view
        && !current.is_null()
        && libc::strcmp(current, source) == 0
        && permitted(w, current);
    g_free(source.cast());
    let decision = if still_valid {
        media_permission_decision(result)
    } else {
        Some(false)
    };
    match decision {
        Some(true) => webkit_permission_request_allow(request),
        Some(false) => webkit_permission_request_deny(request),
        None => {}
    }
    g_object_unref(view.cast());
    g_object_unref(request.cast());
    decision.is_some() as gboolean
}

#[cfg(test)]
mod permission_tests {
    use super::{media_permission_decision, media_permission_kind};

    #[test]
    fn media_kinds_reject_display_and_empty_requests() {
        assert_eq!(
            media_permission_kind(true, false, false),
            Some(&b"microphone\0"[..])
        );
        assert_eq!(
            media_permission_kind(false, true, false),
            Some(&b"camera\0"[..])
        );
        assert_eq!(
            media_permission_kind(true, true, false),
            Some(&b"camera+microphone\0"[..])
        );
        for audio in [false, true] {
            for video in [false, true] {
                assert_eq!(media_permission_kind(audio, video, true), None);
            }
        }
        assert_eq!(media_permission_kind(false, false, false), None);
    }

    #[test]
    fn managed_results_map_to_webkit_decisions() {
        assert_eq!(media_permission_decision(0), None);
        assert_eq!(media_permission_decision(1), Some(true));
        assert_eq!(media_permission_decision(2), Some(false));
        assert_eq!(media_permission_decision(-1), Some(false));
        assert_eq!(media_permission_decision(3), Some(false));
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_send(id: i32, message: *const std::ffi::c_char) {
    let w = lookup(id);
    if w.is_null()
        || (*w).view.is_null()
        || (*w).privileged == 0
        || message.is_null()
        || !permitted(w, webkit_web_view_get_uri((*w).view))
    {
        return;
    }
    let mut js = b"globalThis.__sharpiteReceive(\"".to_vec();
    for &byte in std::ffi::CStr::from_ptr(message).to_bytes() {
        if byte == b'\\' || byte == b'"' {
            js.push(b'\\');
            js.push(byte);
        } else if byte < 32 {
            const HEX: &[u8] = b"0123456789abcdef";
            js.extend_from_slice(b"\\u00");
            js.push(HEX[(byte >> 4) as usize]);
            js.push(HEX[(byte & 15) as usize]);
        } else {
            js.push(byte);
        }
    }
    js.extend_from_slice(b"\")\0");
    webkit_web_view_evaluate_javascript(
        (*w).view,
        js.as_ptr().cast(),
        -1,
        null_mut(),
        null_mut(),
        null_mut(),
        None,
        null_mut(),
    );
}

#[no_mangle]
pub unsafe extern "C" fn sp_chromium_parent(id: i32, width: *mut i32, height: *mut i32) -> usize {
    let w = lookup(id);
    if CHROMIUM == 0 || w.is_null() || width.is_null() || height.is_null() {
        return 0;
    }
    if sp_chromium_wayland() != 0 {
        *width = gtk_widget_get_allocated_width((*w).surface);
        *height = gtk_widget_get_allocated_height((*w).surface);
        return id as usize;
    }
    let parent = gtk_widget_get_window((*w).surface);
    if parent.is_null() || g_type_check_instance_is_a(parent.cast(), gdk_x11_window_get_type()) == 0
    {
        return 0;
    }
    let scale = gdk_window_get_scale_factor(parent);
    *width = gdk_window_get_width(parent) * scale;
    *height = gdk_window_get_height(parent) * scale;
    gdk_x11_window_get_xid(parent) as usize
}

unsafe extern "C" fn theme_changed(_: *mut GObject, _: *mut GParamSpec, _: gpointer) {
    let theme = services::sp_theme();
    if QUITTING == 0 && theme >= 0 {
        emit(
            0,
            SP_THEME_CHANGED,
            if theme != 0 {
                b"dark\0".as_ptr().cast_mut().cast()
            } else {
                b"light\0".as_ptr().cast_mut().cast()
            },
            std::ptr::null(),
        );
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_init(e: sp_event_fn, a: sp_asset_fn, upload: sp_upload_fn) -> i32 {
    if g_getenv(b"GDK_BACKEND\0".as_ptr().cast()).is_null() && gdk_display_get_default().is_null() {
        let session = g_getenv(b"XDG_SESSION_TYPE\0".as_ptr().cast());
        if g_strcmp0(session, b"x11\0".as_ptr().cast()) == 0 {
            gdk_set_allowed_backends(b"x11,wayland,*\0".as_ptr().cast());
        } else if g_strcmp0(session, b"wayland\0".as_ptr().cast()) == 0 {
            gdk_set_allowed_backends(b"wayland,x11,*\0".as_ptr().cast());
        }
    }
    if e.is_none() || a.is_none() || upload.is_none() || gtk_init_check(null_mut(), null_mut()) == 0
    {
        return 0;
    }
    if g_strcmp0(
        g_getenv(b"SHARPITE_TRACE\0".as_ptr().cast()),
        b"1\0".as_ptr().cast(),
    ) == 0
    {
        g_print(
            b"Sharpite GTK display: %s\n\0".as_ptr().cast(),
            g_type_name_from_instance(gdk_display_get_default().cast()),
        );
    }
    if CHROMIUM != 0
        && sp_chromium_wayland() == 0
        && g_type_check_instance_is_a(gdk_display_get_default().cast(), gdk_x11_display_get_type())
            == 0
    {
        return 0;
    }
    EVENTS = e;
    ASSETS = a;
    UPLOADS = upload;
    super::cursor_appearance::observe_seats();
    let symbol = libc::dlsym(
        libc::RTLD_DEFAULT,
        b"webkit_uri_scheme_request_get_http_body\0".as_ptr().cast(),
    );
    REQUEST_BODY = if symbol.is_null() {
        None
    } else {
        Some(std::mem::transmute(symbol))
    };
    let settings = gtk_settings_get_default();
    let callback = Some(std::mem::transmute::<
        unsafe extern "C" fn(*mut GObject, *mut GParamSpec, gpointer),
        unsafe extern "C" fn(),
    >(theme_changed));
    g_signal_connect_data(
        settings.cast(),
        b"notify::gtk-theme-name\0".as_ptr().cast(),
        callback,
        null_mut(),
        None,
        0,
    );
    g_signal_connect_data(
        settings.cast(),
        b"notify::gtk-application-prefer-dark-theme\0"
            .as_ptr()
            .cast(),
        callback,
        null_mut(),
        None,
        0,
    );
    WINDOWS = g_hash_table_new(Some(g_direct_hash), Some(g_direct_equal));
    super::transient_hide::initialize();
    if CHROMIUM == 0 {
        assets::register_assets(webkit_web_context_get_default());
    }
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_app_icon(
    _: *const std::ffi::c_char,
    image: *const c_void,
    length: i32,
) {
    let stream = g_memory_input_stream_new_from_data(image, length as gssize, None);
    APP_ICON = gdk_pixbuf_new_from_stream(stream, null_mut(), null_mut());
    g_object_unref(stream.cast());
}
#[no_mangle]
pub unsafe extern "C" fn sp_app_icon_file(path: *const std::ffi::c_char) -> i32 {
    if path.is_null() || g_path_is_absolute(path) == 0 {
        return 0;
    }
    let ext = libc::strrchr(path, b'.' as i32);
    if ext.is_null() || g_ascii_strcasecmp(ext, b".png\0".as_ptr().cast()) != 0 {
        return 0;
    }
    let icon = gdk_pixbuf_new_from_file(path, null_mut());
    if icon.is_null() {
        return 0;
    }
    if !APP_ICON.is_null() {
        g_object_unref(APP_ICON.cast());
    }
    APP_ICON = icon;
    1
}

unsafe fn local(uri: *const std::ffi::c_char) -> bool {
    if uri.is_null() {
        return false;
    }
    let value = std::ffi::CStr::from_ptr(uri).to_bytes();
    if value.starts_with(b"sharpite://localhost/") {
        return true;
    }
    let mut name = RESOURCE_SCHEMES;
    while !name.is_null() && !(*name).is_null() {
        let prefix = std::ffi::CStr::from_ptr(*name).to_bytes();
        if value.starts_with(prefix) && value[prefix.len()..].starts_with(b"://localhost/") {
            return true;
        }
        name = name.add(1);
    }
    false
}

unsafe extern "C" fn message(
    _: *mut WebKitUserContentManager,
    result: *mut WebKitJavascriptResult,
    data: gpointer,
) {
    let w = data as *mut SharpiteWindow;
    let uri = webkit_web_view_get_uri((*w).view);
    if (*w).privileged == 0 || !permitted(w, uri) {
        return;
    }
    let value = webkit_javascript_result_get_js_value(result);
    if jsc_value_is_string(value) == 0 {
        return;
    }
    let text = jsc_value_to_string(value);
    emit((*w).id, SP_MESSAGE, text, uri);
    g_free(text.cast());
}
unsafe extern "C" fn policy(
    _: *mut WebKitWebView,
    decision: *mut WebKitPolicyDecision,
    kind: WebKitPolicyDecisionType,
    data: gpointer,
) -> gboolean {
    let w = data as *mut SharpiteWindow;
    if kind == WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION {
        let action = webkit_navigation_policy_decision_get_navigation_action(decision.cast());
        let request = webkit_navigation_action_get_request(action);
        let uri = webkit_uri_request_get_uri(request);
        if ((*w).privileged != 0 && !permitted(w, uri))
            || emit((*w).id, SP_NAVIGATING, uri, std::ptr::null()) != 0
        {
            webkit_policy_decision_ignore(decision);
            return 1;
        }
    } else if kind == WEBKIT_POLICY_DECISION_TYPE_NEW_WINDOW_ACTION {
        webkit_policy_decision_ignore(decision);
        return 1;
    }
    0
}
unsafe extern "C" fn load(view: *mut WebKitWebView, event: WebKitLoadEvent, data: gpointer) {
    let w = data as *mut SharpiteWindow;
    if event == WEBKIT_LOAD_STARTED {
        (*w).load_failed = 0;
    }
    if event == WEBKIT_LOAD_COMMITTED {
        (*w).ready = 0;
        emit(
            (*w).id,
            SP_COMMITTED,
            webkit_web_view_get_uri(view),
            std::ptr::null(),
        );
    }
    if event == WEBKIT_LOAD_FINISHED && (*w).load_failed == 0 {
        (*w).ready = 1;
        emit(
            (*w).id,
            SP_READY,
            webkit_web_view_get_uri(view),
            std::ptr::null(),
        );
    }
}
unsafe extern "C" fn load_failed(
    _: *mut WebKitWebView,
    event: WebKitLoadEvent,
    _: *const std::ffi::c_char,
    error: *mut GError,
    data: gpointer,
) -> gboolean {
    let w = data as *mut SharpiteWindow;
    (*w).load_failed = 1;
    if g_error_matches(
        error,
        webkit_network_error_quark(),
        WEBKIT_NETWORK_ERROR_CANCELLED as i32,
    ) == 0
        && g_error_matches(
            error,
            webkit_policy_error_quark(),
            WEBKIT_POLICY_ERROR_FRAME_LOAD_INTERRUPTED_BY_POLICY_CHANGE as i32,
        ) == 0
    {
        emit(
            (*w).id,
            if event == WEBKIT_LOAD_COMMITTED {
                SP_LOAD_FAILED
            } else {
                SP_PROVISIONAL_FAILED
            },
            (*error).message,
            std::ptr::null(),
        );
    }
    1
}
unsafe extern "C" fn process_terminated(
    _: *mut WebKitWebView,
    _: WebKitWebProcessTerminationReason,
    data: gpointer,
) {
    let w = data as *mut SharpiteWindow;
    (*w).ready = 0;
    if QUITTING == 0 {
        emit(
            (*w).id,
            SP_PROCESS_LOST,
            b"WebKit web process terminated\0".as_ptr().cast(),
            std::ptr::null(),
        );
    }
}

macro_rules! connect {
    ($object:expr, $name:expr, $callback:expr, $data:expr, $flags:expr) => {
        g_signal_connect_data(
            ($object).cast(),
            ($name).as_ptr().cast(),
            Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                $callback as *const (),
            )),
            ($data).cast(),
            None,
            $flags,
        )
    };
}
static mut CONTEXTS: *mut GHashTable = null_mut();

unsafe extern "C" fn history_changed(
    _: *mut WebKitBackForwardList,
    _: *mut WebKitBackForwardListItem,
    _: *mut GList,
    data: gpointer,
) {
    if QUITTING == 0 {
        emit(
            (*(data as *mut SharpiteWindow)).id,
            SP_WINDOW_CHANGED,
            std::ptr::null(),
            std::ptr::null(),
        );
    }
}
unsafe extern "C" fn zoom_changed(_: *mut GObject, _: *mut GParamSpec, data: gpointer) {
    if QUITTING == 0 {
        emit(
            (*(data as *mut SharpiteWindow)).id,
            SP_WINDOW_CHANGED,
            std::ptr::null(),
            std::ptr::null(),
        );
    }
}

unsafe extern "C" fn document_title_changed(
    object: *mut GObject,
    _: *mut GParamSpec,
    data: gpointer,
) {
    if QUITTING == 0 {
        let w = data as *mut SharpiteWindow;
        emit(
            (*w).id,
            SP_DOCUMENT_TITLE_CHANGED,
            webkit_web_view_get_title(object.cast()),
            null(),
        );
    }
}

struct WebViewSettings {
    javascript: bool,
    user_agent: *const std::ffi::c_char,
}

fn valid_user_agent(value: &[u8]) -> bool {
    (1..=1024).contains(&value.len())
        && value.first() != Some(&b' ')
        && value.last() != Some(&b' ')
        && value.iter().all(|byte| matches!(byte, b' '..=b'~'))
}

#[cfg(test)]
#[test]
fn user_agent_rejects_non_ascii_controls_and_bad_lengths() {
    assert!(valid_user_agent(b"Sharpite/1.0 (Sample)"));
    assert!(valid_user_agent(&[b'x'; 1024]));
    assert!(!valid_user_agent(&[b'x'; 1025]));
    for rejected in [
        b"".as_slice(),
        b" leading",
        b"trailing ",
        b"a\r\nb",
        b"a\x00b",
        b"a\x1fb",
        b"a\x7fb",
        b"a\xffb",
    ] {
        assert!(!valid_user_agent(rejected));
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_set_background_color(
    id: i32,
    red: u8,
    green: u8,
    blue: u8,
    alpha: u8,
) -> i32 {
    let w = lookup(id);
    if w.is_null() || (*w).view.is_null() {
        return 0;
    }
    let color = GdkRGBA {
        red: f64::from(red) / 255.0,
        green: f64::from(green) / 255.0,
        blue: f64::from(blue) / 255.0,
        alpha: f64::from(alpha) / 255.0,
    };
    webkit_web_view_set_background_color((*w).view, &color);
    let mut actual = GdkRGBA {
        red: 0.0,
        green: 0.0,
        blue: 0.0,
        alpha: 0.0,
    };
    webkit_web_view_get_background_color((*w).view, &mut actual);
    ((actual.red - color.red).abs() < 0.00001
        && (actual.green - color.green).abs() < 0.00001
        && (actual.blue - color.blue).abs() < 0.00001
        && (actual.alpha - color.alpha).abs() < 0.00001) as i32
}

// Test-only observation of the actual WebKit property; never exported by normal builds.
#[cfg(feature = "webview-background-test")]
#[no_mangle]
pub unsafe extern "C" fn sp_test_webview_background_color(id: i32) -> i64 {
    let w = lookup(id);
    if w.is_null() || (*w).view.is_null() {
        return -1;
    }
    let mut color = GdkRGBA {
        red: 0.0,
        green: 0.0,
        blue: 0.0,
        alpha: 0.0,
    };
    webkit_web_view_get_background_color((*w).view, &mut color);
    let byte = |v: f64| (v * 255.0).round() as u32;
    i64::from(byte(color.red) << 24 | byte(color.green) << 16 | byte(color.blue) << 8 | byte(color.alpha))
}

unsafe fn create_webview(
    w: *mut SharpiteWindow,
    url: *const std::ffi::c_char,
    init_js: *const std::ffi::c_char,
    transparent: i32,
    profile: *const std::ffi::c_char,
    options: WebViewSettings,
    is_private: bool,
) -> *mut GtkWidget {
    let private = if is_private {
        let Some(context) = private_sessions::EphemeralContext::new() else {
            return null_mut();
        };
        Some(context)
    } else {
        None
    };
    (*w).privileged = local(url) as gboolean;
    if (*w).privileged != 0 || g_str_has_prefix(url, b"http://127.0.0.1:\0".as_ptr().cast()) != 0 {
        let authority = libc::strstr(url, b"://\0".as_ptr().cast());
        let end = libc::strchr(authority.add(3), b'/' as i32);
        (*w).origin = if end.is_null() {
            g_strdup(url)
        } else {
            g_strndup(url, end.offset_from(url) as gsize)
        };
        (*w).privileged = 1;
    }
    let manager = webkit_user_content_manager_new();
    if options.javascript && (*w).privileged != 0 {
        webkit_user_content_manager_register_script_message_handler(
            manager,
            b"sharpite\0".as_ptr().cast(),
        );
        connect!(
            manager,
            b"script-message-received::sharpite\0",
            message,
            w,
            0
        );
    }
    if options.javascript && (*w).privileged != 0 && !init_js.is_null() {
        let script = webkit_user_script_new(
            init_js,
            WEBKIT_USER_CONTENT_INJECT_TOP_FRAME,
            WEBKIT_USER_SCRIPT_INJECT_AT_DOCUMENT_START,
            std::ptr::null(),
            std::ptr::null(),
        );
        webkit_user_content_manager_add_script(manager, script);
        webkit_user_script_unref(script);
    }
    let mut context = private.as_ref().map_or_else(
        || webkit_web_context_get_default(),
        private_sessions::EphemeralContext::as_ptr,
    );
    if private.is_none() && !profile.is_null() && *profile != 0 {
        if CONTEXTS.is_null() {
            CONTEXTS = g_hash_table_new_full(
                Some(g_str_hash),
                Some(g_str_equal),
                Some(g_free),
                Some(g_object_unref),
            );
        }
        context = g_hash_table_lookup(CONTEXTS, profile.cast()).cast();
        if context.is_null() {
            let data = g_build_filename(
                g_get_user_data_dir(),
                b"sharpite\0".as_ptr().cast::<std::ffi::c_char>(),
                b"profiles\0".as_ptr().cast::<std::ffi::c_char>(),
                profile,
                std::ptr::null::<std::ffi::c_char>(),
            );
            let cache = g_build_filename(
                g_get_user_cache_dir(),
                b"sharpite\0".as_ptr().cast::<std::ffi::c_char>(),
                b"profiles\0".as_ptr().cast::<std::ffi::c_char>(),
                profile,
                std::ptr::null::<std::ffi::c_char>(),
            );
            let site = webkit_website_data_manager_new(
                b"base-data-directory\0".as_ptr().cast(),
                data,
                b"base-cache-directory\0"
                    .as_ptr()
                    .cast::<std::ffi::c_char>(),
                cache,
                std::ptr::null::<std::ffi::c_char>(),
            );
            context = webkit_web_context_new_with_website_data_manager(site);
            g_mkdir_with_parents(data, 0o700);
            let cookies = g_build_filename(
                data,
                b"cookies.sqlite\0".as_ptr().cast::<std::ffi::c_char>(),
                std::ptr::null::<std::ffi::c_char>(),
            );
            webkit_cookie_manager_set_persistent_storage(
                webkit_web_context_get_cookie_manager(context),
                cookies,
                WEBKIT_COOKIE_PERSISTENT_STORAGE_SQLITE,
            );
            g_free(cookies.cast());
            g_object_unref(site.cast());
            g_free(data.cast());
            g_free(cache.cast());
            assets::register_assets(context);
            g_hash_table_insert(CONTEXTS, g_strdup(profile).cast(), context.cast());
        }
    }
    assets::register_resource_schemes(context);
    #[cfg(all(feature = "linux-webdriver-test", debug_assertions))]
    let controlled = webdriver::requested();
    #[cfg(not(all(feature = "linux-webdriver-test", debug_assertions)))]
    let controlled = false;
    (*w).view = g_object_new(
        webkit_web_view_get_type(),
        b"web-context\0".as_ptr().cast(),
        context,
        b"user-content-manager\0"
            .as_ptr()
            .cast::<std::ffi::c_char>(),
        manager,
        b"is-controlled-by-automation\0"
            .as_ptr()
            .cast::<std::ffi::c_char>(),
        controlled as i32,
        std::ptr::null::<std::ffi::c_char>(),
    )
    .cast();
    g_object_unref(manager.cast());
    if (*w).view.is_null() {
        return null_mut();
    }
    if is_private
        && (webkit_web_view_get_context((*w).view) != context
            || webkit_web_view_is_ephemeral((*w).view) == 0)
    {
        discard_unparented_view(w);
        return null_mut();
    }
    let downloads_blocked = downloads::take_blocked((*w).id);
    let download_policy = downloads::take_host((*w).id);
    #[cfg(all(feature = "linux-webdriver-test", debug_assertions))]
    if controlled {
        webdriver::enable(context, (*w).view, (*w).window);
    }
    let settings = webkit_web_view_get_settings((*w).view);
    if !options.javascript {
        webkit_settings_set_enable_javascript(settings, 0);
    }
    if !options.user_agent.is_null() {
        webkit_settings_set_user_agent(settings, options.user_agent);
    }
    if (downloads_blocked && !downloads::block_for_view(context, (*w).view))
        || download_policy.is_some_and(|policy| !downloads::host_for_view(context, (*w).view, policy))
        || (!options.javascript && webkit_settings_get_enable_javascript(settings) != 0)
        || (!options.user_agent.is_null()
            && g_strcmp0(webkit_settings_get_user_agent(settings), options.user_agent) != 0)
    {
        discard_unparented_view(w);
        return null_mut();
    }
    if transparent != 0 {
        let clear = GdkRGBA {
            red: 0.0,
            green: 0.0,
            blue: 0.0,
            alpha: 0.0,
        };
        webkit_web_view_set_background_color((*w).view, &clear);
    }
    g_object_set_data(
        (*w).view.cast(),
        b"sharpite-window\0".as_ptr().cast(),
        w.cast(),
    );
    if emit(
        (*w).id,
        SP_PERMISSION,
        b"enabled\0".as_ptr().cast(),
        b"\0".as_ptr().cast(),
    ) == 1
    {
        connect!((*w).view, b"permission-request\0", permission_request, w, 0);
    }
    connect!((*w).view, b"notify::zoom-level\0", zoom_changed, w, 0);
    connect!((*w).view, b"notify::title\0", document_title_changed, w, 0);
    connect!(
        webkit_web_view_get_back_forward_list((*w).view),
        b"changed\0",
        history_changed,
        w,
        0
    );
    connect!((*w).view, b"decide-policy\0", policy, w, 0);
    connect!((*w).view, b"load-changed\0", load, w, 0);
    connect!((*w).view, b"load-failed\0", load_failed, w, 0);
    connect!(
        (*w).view,
        b"web-process-terminated\0",
        process_terminated,
        w,
        0
    );
    (*w).view.cast()
}

unsafe fn discard_unparented_view(w: *mut SharpiteWindow) {
    // The unparented widget still holds its floating reference.
    g_object_ref_sink((*w).view.cast());
    g_object_unref((*w).view.cast());
    (*w).view = null_mut();
}

unsafe extern "C" fn close_cb(_: *mut GtkWidget, _: *mut GdkEvent, data: gpointer) -> gboolean {
    let w = data as *mut SharpiteWindow;
    (QUITTING == 0 && emit((*w).id, SP_CLOSING, std::ptr::null(), std::ptr::null()) != 0)
        as gboolean
}
unsafe fn disconnect(object: gpointer, data: gpointer) {
    g_signal_handlers_disconnect_matched(
        object,
        G_SIGNAL_MATCH_DATA,
        0,
        0,
        null_mut(),
        null_mut(),
        data,
    );
}
unsafe extern "C" fn destroyed(_: *mut GtkWidget, data: gpointer) {
    let w = data as *mut SharpiteWindow;
    let id = (*w).id;
    if !(*w).context_menu.is_null() {
        gtk_widget_destroy((*w).context_menu);
    }
    disconnect((*w).window.cast(), data);
    disconnect((*w).surface.cast(), data);
    super::file_drag::destroyed(id);
    super::cursor_appearance::destroyed(id);
    if !(*w).pixels.is_null() {
        cairo_surface_destroy((*w).pixels);
    }
    if !(*w).input.is_null() {
        disconnect((*w).input.cast(), data);
        gtk_im_context_set_client_window((*w).input, null_mut());
        g_object_unref((*w).input.cast());
    }
    if !(*w).view.is_null() {
        disconnect((*w).view.cast(), data);
        disconnect(
            webkit_web_view_get_back_forward_list((*w).view).cast(),
            data,
        );
        disconnect(
            webkit_web_view_get_user_content_manager((*w).view).cast(),
            data,
        );
        g_object_set_data(
            (*w).view.cast(),
            b"sharpite-window\0".as_ptr().cast(),
            null_mut(),
        );
    }
    g_hash_table_remove(WINDOWS, id as isize as *const c_void);
    emit(id, SP_CLOSED, std::ptr::null(), std::ptr::null());
    if !(*w).asset_requests.is_null() {
        g_hash_table_unref((*w).asset_requests);
    }
    g_free((*w).origin.cast());
    g_free(w.cast());
}
const WINDOW_BACKGROUND: &[u8] = b"sharpite-window-background\0";
const WINDOW_TRANSPARENT: &[u8] = b"sharpite-window-transparent\0";

#[cfg(feature = "webview-background-test")]
#[no_mangle]
pub unsafe extern "C" fn sp_test_window_background_color(id: i32) -> i64 {
    let w = lookup(id);
    if w.is_null() || (*w).window.is_null() {
        return -1;
    }
    let color =
        g_object_get_data((*w).window.cast(), WINDOW_BACKGROUND.as_ptr().cast()) as *const GdkRGBA;
    if color.is_null() {
        return -1;
    }
    let byte = |v: f64| (v * 255.0).round() as u32;
    i64::from(
        byte((*color).red) << 24
            | byte((*color).green) << 16
            | byte((*color).blue) << 8
            | byte((*color).alpha),
    )
}

#[cfg(feature = "webview-background-test")]
#[no_mangle]
pub unsafe extern "C" fn sp_test_window_background_visual(id: i32) -> i32 {
    let w = lookup(id);
    if w.is_null() || (*w).window.is_null() {
        return 0;
    }
    let widget = (*w).window;
    let rgba = gdk_screen_get_rgba_visual(gtk_widget_get_screen(widget));
    (!rgba.is_null()
        && gtk_widget_get_visual(widget) == rgba
        && !g_object_get_data(widget.cast(), WINDOW_TRANSPARENT.as_ptr().cast()).is_null())
        as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_set_background_color(
    id: i32,
    red: u8,
    green: u8,
    blue: u8,
    alpha: u8,
) -> i32 {
    let w = lookup(id);
    if w.is_null() || (*w).window.is_null() {
        return 0;
    }
    let widget = (*w).window;
    if alpha != 255 {
        let rgba = gdk_screen_get_rgba_visual(gtk_widget_get_screen(widget));
        if rgba.is_null()
            || gtk_widget_get_visual(widget) != rgba
            || g_object_get_data(widget.cast(), WINDOW_TRANSPARENT.as_ptr().cast()).is_null()
        {
            return 0;
        }
    }
    let color = g_malloc0(std::mem::size_of::<GdkRGBA>() as gsize) as *mut GdkRGBA;
    if color.is_null() {
        return 0;
    }
    *color = GdkRGBA {
        red: f64::from(red) / 255.0,
        green: f64::from(green) / 255.0,
        blue: f64::from(blue) / 255.0,
        alpha: f64::from(alpha) / 255.0,
    };
    if gtk_widget_get_app_paintable(widget) == 0 {
        gtk_widget_set_app_paintable(widget, 1);
        connect!(widget, b"draw\0", clear_window, null_mut::<c_void>(), 0);
    }
    g_object_set_data_full(
        widget.cast(),
        WINDOW_BACKGROUND.as_ptr().cast(),
        color.cast(),
        Some(g_free),
    );
    gtk_widget_queue_draw(widget);
    1
}

unsafe extern "C" fn clear_window(
    widget: *mut GtkWidget,
    cr: *mut cairo_t,
    _: gpointer,
) -> gboolean {
    let color =
        g_object_get_data(widget.cast(), WINDOW_BACKGROUND.as_ptr().cast()) as *const GdkRGBA;
    cairo_save(cr);
    cairo_set_operator(cr, CAIRO_OPERATOR_SOURCE);
    if color.is_null() {
        cairo_set_source_rgba(cr, 0.0, 0.0, 0.0, 0.0);
    } else {
        cairo_set_source_rgba(
            cr,
            (*color).red,
            (*color).green,
            (*color).blue,
            (*color).alpha,
        );
    }
    cairo_paint(cr);
    cairo_restore(cr);
    0
}
unsafe extern "C" fn widget_changed(_: *mut GtkWidget, data: gpointer) {
    if QUITTING == 0 {
        emit(
            (*(data as *mut SharpiteWindow)).id,
            SP_WINDOW_CHANGED,
            std::ptr::null(),
            std::ptr::null(),
        );
    }
}
unsafe extern "C" fn window_changed(
    widget: *mut GtkWidget,
    event: *mut GdkEvent,
    data: gpointer,
) -> gboolean {
    if QUITTING == 0 {
        super::transient_hide::owned_focus_changed(widget, event);
        let w = data as *mut SharpiteWindow;
        if (*w).content_limits != 0 {
            apply_size_hints(w, false);
        }
        let display = gtk_widget_get_display(widget);
        let configure = if !event.is_null()
            && gdk_event_get_event_type(event) == GDK_CONFIGURE
            && !display.is_null()
            && g_type_check_instance_is_a(display.cast(), gdk_x11_display_get_type()) != 0
        {
            // Existing consumers ignore this optional geometry-event value.
            c"gtk3-x11-configure".as_ptr()
        } else {
            std::ptr::null()
        };
        emit((*w).id, SP_WINDOW_CHANGED, configure, std::ptr::null());
    }
    0
}
unsafe extern "C" fn surface_resized(
    widget: *mut GtkWidget,
    _: *mut GtkAllocation,
    data: gpointer,
) {
    if gtk_widget_get_realized(widget) != 0 {
        widget_changed(widget, data);
    }
}
unsafe fn set_title_bar_theme(w: *mut SharpiteWindow, theme: i32) -> i32 {
    let widget = (*w).window;
    if !(SP_THEME_SYSTEM..=SP_THEME_DARK).contains(&theme)
        || gtk_window_get_decorated(widget.cast()) == 0
    {
        return 0;
    }
    let window = gtk_widget_get_window(widget);
    if !window.is_null()
        && g_type_check_instance_is_a(window.cast(), gdk_x11_window_get_type()) != 0
    {
        (*w).title_bar_theme = theme;
        if theme == SP_THEME_SYSTEM && services::sp_theme() != 1 {
            gdk_property_delete(
                window,
                gdk_atom_intern_static_string(b"_GTK_THEME_VARIANT\0".as_ptr().cast()),
            );
        } else {
            gdk_x11_window_set_theme_variant(
                window,
                if theme == SP_THEME_LIGHT {
                    b"light\0".as_ptr().cast_mut().cast()
                } else {
                    b"dark\0".as_ptr().cast_mut().cast()
                },
            );
        }
        return 1;
    }
    (theme == SP_THEME_SYSTEM) as i32
}
unsafe extern "C" fn refresh_window_style(widget: *mut GtkWidget, data: gpointer) {
    let w = data as *mut SharpiteWindow;
    if (*w).title_bar_theme != SP_THEME_SYSTEM && gtk_widget_get_realized(widget) != 0 {
        set_title_bar_theme(w, (*w).title_bar_theme);
    }
    if (*w).content_limits != 0 {
        apply_size_hints(w, false);
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_create_window(
    id: i32,
    title: *const std::ffi::c_char,
    width: i32,
    height: i32,
    url: *const std::ffi::c_char,
    init_js: *const std::ffi::c_char,
    transparent: i32,
    borderless: i32,
    profile: *const std::ffi::c_char,
    title_bar_theme: i32,
) -> i32 {
    create_window(
        id,
        title,
        width,
        height,
        url,
        init_js,
        transparent,
        borderless,
        profile,
        title_bar_theme,
        WebViewSettings {
            javascript: true,
            user_agent: null(),
        },
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_create_window_without_javascript(
    id: i32,
    title: *const std::ffi::c_char,
    width: i32,
    height: i32,
    url: *const std::ffi::c_char,
    _init_js: *const std::ffi::c_char,
    transparent: i32,
    borderless: i32,
    profile: *const std::ffi::c_char,
    title_bar_theme: i32,
) -> i32 {
    if CHROMIUM != 0 {
        return 0;
    }
    create_window(
        id,
        title,
        width,
        height,
        url,
        null(),
        transparent,
        borderless,
        profile,
        title_bar_theme,
        WebViewSettings {
            javascript: false,
            user_agent: null(),
        },
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_create_window_with_user_agent(
    id: i32,
    title: *const std::ffi::c_char,
    width: i32,
    height: i32,
    url: *const std::ffi::c_char,
    init_js: *const std::ffi::c_char,
    transparent: i32,
    borderless: i32,
    profile: *const std::ffi::c_char,
    title_bar_theme: i32,
    user_agent: *const std::ffi::c_char,
    disable_javascript: i32,
) -> i32 {
    if CHROMIUM != 0 || !matches!(disable_javascript, 0 | 1) || user_agent.is_null() {
        return 0;
    }
    let len = libc::strnlen(user_agent, 1025);
    if !valid_user_agent(std::slice::from_raw_parts(user_agent.cast(), len)) {
        return 0;
    }
    create_window(
        id,
        title,
        width,
        height,
        url,
        init_js,
        transparent,
        borderless,
        profile,
        title_bar_theme,
        WebViewSettings {
            javascript: disable_javascript == 0,
            user_agent,
        },
    )
}

unsafe fn create_window(
    id: i32,
    title: *const std::ffi::c_char,
    width: i32,
    height: i32,
    url: *const std::ffi::c_char,
    init_js: *const std::ffi::c_char,
    transparent: i32,
    borderless: i32,
    profile: *const std::ffi::c_char,
    title_bar_theme: i32,
    options: WebViewSettings,
) -> i32 {
    let is_private = private_sessions::take(id);
    if WINDOWS.is_null()
        || id <= 0
        || !lookup(id).is_null()
        || url.is_null()
        || (is_private && CHROMIUM != 0)
    {
        return 0;
    }
    if CHROMIUM == 0
        && !profile.is_null()
        && !std::ffi::CStr::from_ptr(profile)
            .to_bytes()
            .iter()
            .all(u8::is_ascii_alphanumeric)
    {
        return 0;
    }
    let w = g_malloc0(std::mem::size_of::<SharpiteWindow>() as gsize) as *mut SharpiteWindow;
    (*w).id = id;
    (*w).window = gtk_window_new(GTK_WINDOW_TOPLEVEL);
    let icon = app_icon::current();
    if !icon.is_null() {
        gtk_window_set_icon((*w).window.cast(), icon);
    }
    if borderless != 0 {
        gtk_window_set_decorated((*w).window.cast(), 0);
    }
    if transparent != 0 {
        let screen = gtk_widget_get_screen((*w).window);
        let visual = gdk_screen_get_rgba_visual(screen);
        if !visual.is_null() {
            gtk_widget_set_visual((*w).window, visual);
        }
        gtk_widget_set_app_paintable((*w).window, 1);
        g_object_set_data(
            (*w).window.cast(),
            WINDOW_TRANSPARENT.as_ptr().cast(),
            1usize as gpointer,
        );
        connect!(
            (*w).window,
            b"draw\0",
            clear_window,
            null_mut::<c_void>(),
            0
        );
    }
    gtk_window_set_title(
        (*w).window.cast(),
        if title.is_null() {
            b"\0".as_ptr().cast()
        } else {
            title
        },
    );
    gtk_window_set_default_size((*w).window.cast(), width, height);
    (*w).box_ = gtk_box_new(GTK_ORIENTATION_VERTICAL, 0);
    gtk_container_add((*w).window.cast(), (*w).box_);
    if CHROMIUM != 0 {
        (*w).surface = gtk_drawing_area_new();
        if sp_chromium_wayland() != 0 {
            enable_wayland_surface(w);
        } else {
            let screen = gtk_widget_get_screen((*w).window);
            let visual = XDefaultVisualOfScreen(gdk_x11_screen_get_xscreen(screen));
            gtk_widget_set_visual(
                (*w).surface,
                gdk_x11_screen_lookup_visual(screen, (*visual).visualid),
            );
        }
        connect!((*w).surface, b"size-allocate\0", surface_resized, w, 0);
    } else {
        (*w).surface = create_webview(w, url, init_js, transparent, profile, options, is_private);
        if (*w).surface.is_null() {
            gtk_widget_destroy((*w).window);
            g_free((*w).origin.cast());
            g_free(w.cast());
            return 0;
        }
    }
    gtk_box_pack_end((*w).box_.cast(), (*w).surface, 1, 1, 0);
    for signal in [
        b"configure-event\0".as_slice(),
        b"window-state-event\0",
        b"focus-in-event\0",
        b"focus-out-event\0",
    ] {
        connect!((*w).window, signal, window_changed, w, 0);
    }
    for signal in [b"show\0".as_slice(), b"hide\0"] {
        connect!((*w).window, signal, widget_changed, w, 0);
    }
    connect!((*w).window, b"delete-event\0", close_cb, w, 0);
    connect!((*w).window, b"destroy\0", destroyed, w, 0);
    g_hash_table_insert(WINDOWS, id as isize as gpointer, w.cast());
    super::transient_hide::attach(id, (*w).window);
    super::window_resize::track_press(w);
    super::cursor_appearance::attach(w);
    (*w).title_bar_theme = title_bar_theme;
    connect!(
        (*w).window,
        b"map\0",
        refresh_window_style,
        w,
        G_CONNECT_AFTER
    );
    connect!(
        (*w).window,
        b"style-updated\0",
        refresh_window_style,
        w,
        G_CONNECT_AFTER
    );
    let widget = g_object_ref((*w).window.cast()) as *mut GtkWidget;
    gtk_widget_show_all(widget);
    let alive = lookup(id) == w && (*w).window == widget;
    g_object_unref(widget.cast());
    if !alive {
        return 0;
    }
    if !(*w).view.is_null() {
        webkit_web_view_load_uri((*w).view, url);
    } else if sp_chromium_wayland() != 0 {
        gtk_widget_grab_focus((*w).surface);
    } else {
        let parent = gtk_widget_get_window((*w).surface);
        if parent.is_null() || gdk_window_ensure_native(parent) == 0 {
            gtk_widget_destroy((*w).window);
            return 0;
        }
        gdk_display_sync(gtk_widget_get_display((*w).surface));
    }
    1
}

unsafe fn apply_size_hints(w: *mut SharpiteWindow, force: bool) {
    let (mut horizontal, mut vertical) = (0, 0);
    let window: *mut GtkWindow = (*w).window.cast();
    let surface = gtk_widget_get_window((*w).window);
    if (*w).content_limits != 0 && !surface.is_null() && gtk_widget_get_mapped((*w).window) != 0 {
        let (mut width, mut height) = (0, 0);
        gtk_window_get_size(window, &mut width, &mut height);
        horizontal = (gdk_window_get_width(surface) - width).max(0);
        vertical = (gdk_window_get_height(surface) - height).max(0);
    }
    let scale = gtk_widget_get_scale_factor((*w).window).max(1);
    if !force
        && horizontal == (*w).hint_width_inset
        && vertical == (*w).hint_height_inset
        && scale == (*w).hint_scale
    {
        return;
    }
    (*w).hint_width_inset = horizontal;
    (*w).hint_height_inset = vertical;
    (*w).hint_scale = scale;
    let limit = (i32::MAX - i16::MAX as i32) / scale;
    let bound = |v: i32, inset: i32, fallback: i32| {
        if v != 0 {
            ((v as i64 + inset as i64).min(limit as i64)) as i32
        } else {
            fallback
        }
    };
    let mut geometry = GdkGeometry {
        min_width: bound((*w).min_width, horizontal, -1),
        min_height: bound((*w).min_height, vertical, -1),
        max_width: bound((*w).max_width, horizontal, limit),
        max_height: bound((*w).max_height, vertical, limit),
        ..std::mem::zeroed()
    };
    let mut hints = 0;
    if (*w).min_width != 0 || (*w).min_height != 0 {
        hints |= GDK_HINT_MIN_SIZE;
    }
    if (*w).max_width != 0 || (*w).max_height != 0 {
        hints |= GDK_HINT_MAX_SIZE;
    }
    gtk_window_set_geometry_hints(window, null_mut(), &mut geometry, hints);
}
unsafe fn constrain_size(w: *mut SharpiteWindow, width: &mut i32, height: &mut i32) {
    *width = (*width).max((*w).min_width);
    *height = (*height).max((*w).min_height);
    if (*w).max_width != 0 {
        *width = (*width).min((*w).max_width);
    }
    if (*w).max_height != 0 {
        *height = (*height).min((*w).max_height);
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_set_size_constraints(
    id: i32,
    min_width: i32,
    min_height: i32,
    max_width: i32,
    max_height: i32,
) -> i32 {
    let w = lookup(id);
    if w.is_null() || QUITTING != 0 {
        return 0;
    }
    (*w).min_width = min_width;
    (*w).min_height = min_height;
    (*w).max_width = max_width;
    (*w).max_height = max_height;
    (*w).content_limits = 1;
    apply_size_hints(w, true);
    let surface = gtk_widget_get_window((*w).window);
    if !surface.is_null()
        && gdk_window_get_state(surface)
            & (GDK_WINDOW_STATE_FULLSCREEN
                | GDK_WINDOW_STATE_MAXIMIZED
                | GDK_WINDOW_STATE_ICONIFIED)
            == 0
    {
        let (mut width, mut height) = (0, 0);
        gtk_window_get_size((*w).window.cast(), &mut width, &mut height);
        let (mut requested_width, mut requested_height) = (width, height);
        constrain_size(w, &mut requested_width, &mut requested_height);
        if requested_width != width || requested_height != height {
            gtk_window_resize((*w).window.cast(), requested_width, requested_height);
        }
    }
    1
}
#[no_mangle]
pub unsafe extern "C" fn sp_control(
    id: i32,
    command: i32,
    mut a: i32,
    mut b: i32,
    text: *const std::ffi::c_char,
) -> i32 {
    let w = lookup(id);
    if w.is_null() || QUITTING != 0 {
        return 0;
    }
    let win: *mut GtkWindow = (*w).window.cast();
    match command {
        SP_TITLE => gtk_window_set_title(
            win,
            if text.is_null() {
                b"\0".as_ptr().cast()
            } else {
                text
            },
        ),
        SP_SIZE => {
            if (*w).content_limits != 0 {
                constrain_size(w, &mut a, &mut b);
            }
            gtk_window_resize(win, a, b);
        }
        SP_POSITION => gtk_window_move(win, a, b),
        SP_CENTER => {
            gtk_window_set_position(win, GTK_WIN_POS_CENTER_ALWAYS);
            gtk_window_set_position(win, GTK_WIN_POS_CENTER);
        }
        SP_FOCUS => gtk_window_present(win),
        SP_TOPMOST => {
            g_object_set_data(
                win.cast(),
                window_order::TOPMOST_KEY.as_ptr(),
                (a != 0) as usize as gpointer,
            );
            gtk_window_set_keep_above(win, (a != 0) as gboolean);
        }
        SP_RESIZABLE => gtk_window_set_resizable(win, (a != 0) as gboolean),
        SP_DECORATIONS => {
            if a != 0 && a != 1 {
                return 0;
            }
            if gtk_window_get_decorated(win) != a {
                let widget = g_object_ref(win.cast()) as *mut GtkWidget;
                gtk_window_set_decorated(win, a);
                if lookup(id) == w && (*w).window == widget {
                    refresh_window_style(widget, w.cast());
                    if lookup(id) == w && (*w).window == widget {
                        widget_changed(widget, w.cast());
                    }
                }
                g_object_unref(widget.cast());
            }
        }
        SP_DECORATIONS_QUERY => {
            return if gtk_window_get_decorated(win) != 0 {
                1
            } else {
                2
            }
        }
        SP_FULLSCREEN => {
            if a != 0 {
                gtk_window_fullscreen(win);
            } else {
                gtk_window_unfullscreen(win);
            }
        }
        SP_MIN_SIZE => {
            (*w).min_width = a;
            (*w).min_height = b;
            apply_size_hints(w, true);
        }
        SP_MAX_SIZE => {
            (*w).max_width = a;
            (*w).max_height = b;
            apply_size_hints(w, true);
        }
        SP_ZOOM => {
            if (*w).view.is_null() {
                return 0;
            }
            webkit_web_view_set_zoom_level((*w).view, a as f64 / 100.0);
        }
        SP_NAVIGATE => {
            if (*w).view.is_null() || text.is_null() || *text == 0 {
                return 0;
            }
            webkit_web_view_load_uri((*w).view, text);
        }
        SP_BACK => {
            if (*w).view.is_null() || webkit_web_view_can_go_back((*w).view) == 0 {
                return 0;
            }
            webkit_web_view_go_back((*w).view);
        }
        SP_FORWARD => {
            if (*w).view.is_null() || webkit_web_view_can_go_forward((*w).view) == 0 {
                return 0;
            }
            webkit_web_view_go_forward((*w).view);
        }
        SP_PRINT => {
            if (*w).view.is_null() {
                return 0;
            }
            let operation = webkit_print_operation_new((*w).view);
            webkit_print_operation_run_dialog(operation, win);
            g_object_unref(operation.cast());
        }
        _ => return 0,
    }
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_placement_geometry(
    id: i32,
    relative_to_tray: i32,
    out: *mut sp_placement_info,
) -> i32 {
    let w = lookup(id);
    if w.is_null() || out.is_null() || QUITTING != 0 {
        return 0;
    }
    let display = gtk_widget_get_display((*w).window);
    let surface = gtk_widget_get_window((*w).window);
    if surface.is_null()
        || g_type_check_instance_is_a(display.cast(), gdk_x11_display_get_type()) == 0
    {
        return 0;
    }
    let mut icon: GdkRectangle = std::mem::zeroed();
    let monitor = if relative_to_tray != 0 {
        if TRAY.is_null()
            || gtk_status_icon_is_embedded(TRAY) == 0
            || gtk_status_icon_get_geometry(TRAY, null_mut(), &mut icon, null_mut()) == 0
            || icon.width <= 0
            || icon.height <= 0
        {
            return 0;
        }
        gdk_display_get_monitor_at_point(display, icon.x + icon.width / 2, icon.y + icon.height / 2)
    } else {
        gdk_display_get_monitor_at_window(display, surface)
    };
    if monitor.is_null() {
        return 0;
    }
    let (mut work, mut frame): (GdkRectangle, GdkRectangle) =
        (std::mem::zeroed(), std::mem::zeroed());
    gdk_monitor_get_workarea(monitor, &mut work);
    gdk_window_get_frame_extents(surface, &mut frame);
    if work.width <= 0 || work.height <= 0 || frame.width <= 0 || frame.height <= 0 {
        return 0;
    }
    let (mut x, mut y) = (0, 0);
    gtk_window_get_position((*w).window.cast(), &mut x, &mut y);
    let (mut width, mut height) = (frame.width, frame.height);
    if g_strcmp0(
        gdk_x11_screen_get_window_manager_name(gdk_window_get_screen(surface)),
        b"Weston WM\0".as_ptr().cast(),
    ) == 0
    {
        let shadows = 2 * (32 / gdk_window_get_scale_factor(surface));
        if width - gdk_window_get_width(surface) >= shadows
            && height - gdk_window_get_height(surface) >= shadows
        {
            width -= shadows;
            height -= shadows;
        }
    }
    *out = sp_placement_info {
        work: sp_placement_rect {
            x: work.x,
            y: work.y,
            width: work.width,
            height: work.height,
        },
        icon: sp_placement_rect {
            x: icon.x,
            y: icon.y,
            width: icon.width,
            height: icon.height,
        },
        width,
        height,
        offset_x: x - frame.x,
        offset_y: y - frame.y,
    };
    1
}
#[no_mangle]
pub unsafe extern "C" fn sp_displays(id: i32, ctx: *mut c_void, reply: sp_display_fn) -> i32 {
    let w = lookup(id);
    if w.is_null() || QUITTING != 0 {
        return 0;
    }
    let Some(reply) = reply else { return 0 };
    let display = gtk_widget_get_display((*w).window);
    let surface = gtk_widget_get_window((*w).window);
    let current = if surface.is_null() {
        null_mut()
    } else {
        gdk_display_get_monitor_at_window(display, surface)
    };
    for i in 0..gdk_display_get_n_monitors(display) {
        let monitor = gdk_display_get_monitor(display, i);
        let (mut rect, mut work): (GdkRectangle, GdkRectangle) =
            (std::mem::zeroed(), std::mem::zeroed());
        gdk_monitor_get_geometry(monitor, &mut rect);
        gdk_monitor_get_workarea(monitor, &mut work);
        let info = sp_display_info {
            x: rect.x,
            y: rect.y,
            width: rect.width,
            height: rect.height,
            work_x: work.x,
            work_y: work.y,
            work_width: work.width,
            work_height: work.height,
            scale_percent: gdk_monitor_get_scale_factor(monitor) * 100,
            primary: gdk_monitor_is_primary(monitor),
            current: (monitor == current) as i32,
        };
        reply(ctx, gdk_monitor_get_model(monitor), &info);
    }
    1
}
#[no_mangle]
pub unsafe extern "C" fn sp_inspect(id: i32, out: *mut sp_window_info) -> i32 {
    let w = lookup(id);
    if w.is_null() || out.is_null() {
        return 0;
    }
    *out = sp_window_info::default();
    let win: *mut GtkWindow = (*w).window.cast();
    gtk_window_get_position(win, &mut (*out).x, &mut (*out).y);
    gtk_window_get_size(win, &mut (*out).width, &mut (*out).height);
    (*out).visible = gtk_widget_get_visible((*w).window);
    (*out).focused = gtk_window_is_active(win);
    let surface = gtk_widget_get_window((*w).window);
    let state = if surface.is_null() {
        0
    } else {
        gdk_window_get_state(surface)
    };
    (*out).minimized = (state & GDK_WINDOW_STATE_ICONIFIED != 0) as i32;
    (*out).maximized = (state & GDK_WINDOW_STATE_MAXIMIZED != 0) as i32;
    (*out).fullscreen = (state & GDK_WINDOW_STATE_FULLSCREEN != 0) as i32;
    (*out).topmost = g_object_get_data(win.cast(), window_order::TOPMOST_KEY.as_ptr()) as isize as i32;
    (*out).resizable = gtk_window_get_resizable(win);
    (*out).zoom = 100;
    if !(*w).view.is_null() {
        (*out).zoom = (webkit_web_view_get_zoom_level((*w).view) * 100.0 + 0.5) as i32;
        (*out).can_back = webkit_web_view_can_go_back((*w).view);
        (*out).can_forward = webkit_web_view_can_go_forward((*w).view);
    }
    1
}

unsafe extern "C" fn activated(item: *mut GtkMenuItem, data: gpointer) {
    let id = data as isize as i32;
    let kind = g_object_get_data(item.cast(), b"event-kind\0".as_ptr().cast()) as isize as i32;
    let index = g_object_get_data(item.cast(), b"index\0".as_ptr().cast());
    emit(id, kind, index.cast(), std::ptr::null());
}
unsafe fn build_menu(
    id: i32,
    text: *const std::ffi::c_char,
    kind: i32,
    bar: bool,
    accels: *mut GtkAccelGroup,
) -> *mut GtkWidget {
    let root = if bar {
        gtk_menu_bar_new()
    } else {
        gtk_menu_new()
    };
    let mut levels = [null_mut::<GtkWidget>(); 32];
    levels[0] = root;
    let lines = g_strsplit(
        if text.is_null() {
            b"\0".as_ptr().cast()
        } else {
            text
        },
        b"\n\0".as_ptr().cast(),
        -1,
    );
    let mut i = 0usize;
    while !(*lines.add(i)).is_null() {
        let line = *lines.add(i);
        if *line == 0 && (*lines.add(i + 1)).is_null() {
            break;
        }
        let parts = g_strsplit(line, b"\t\0".as_ptr().cast(), 5);
        let count = g_strv_length(parts);
        let number = |n: usize| libc::strtol(*parts.add(n), null_mut(), 10) as i32;
        let depth = if count == 5 { number(0) } else { 0 };
        let flags = if count == 5 {
            number(1)
        } else if libc::strcmp(line, b"-\0".as_ptr().cast()) == 0 {
            1
        } else {
            0
        };
        let mods = if count == 5 { number(2) } else { 0 };
        let key = if count == 5 {
            *parts.add(3)
        } else {
            b"\0".as_ptr().cast()
        };
        let label = if count == 5 { *parts.add(4) } else { line };
        if !(0..32).contains(&depth) || levels[depth as usize].is_null() {
            g_strfreev(parts);
            i += 1;
            continue;
        }
        for level in levels.iter_mut().skip(depth as usize + 1) {
            *level = null_mut();
        }
        let item = if flags & 1 != 0 {
            gtk_separator_menu_item_new()
        } else if flags & 4 != 0 {
            gtk_check_menu_item_new_with_label(label)
        } else {
            gtk_menu_item_new_with_label(label)
        };
        if flags & 4 != 0 {
            gtk_check_menu_item_set_active(item.cast(), (flags & 8 != 0) as gboolean);
        }
        gtk_widget_set_sensitive(item, (flags & 16 == 0) as gboolean);
        g_object_set_data_full(
            item.cast(),
            b"index\0".as_ptr().cast(),
            g_strdup_printf(b"%d\0".as_ptr().cast(), i as i32).cast(),
            Some(g_free),
        );
        g_object_set_data(
            item.cast(),
            b"event-kind\0".as_ptr().cast(),
            kind as isize as gpointer,
        );
        if flags & 3 == 0 {
            connect!(item, b"activate\0", activated, id as isize as gpointer, 0);
        }
        gtk_menu_shell_append(levels[depth as usize].cast(), item);
        if flags & 2 != 0 && depth < 31 {
            let sub = gtk_menu_new();
            gtk_menu_item_set_submenu(item.cast(), sub);
            levels[depth as usize + 1] = sub;
        }
        if !accels.is_null() && *key != 0 && flags & 3 == 0 {
            let k = gdk_keyval_from_name(key);
            let mut mask = 0;
            if mods & 1 != 0 {
                mask |= GDK_MOD1_MASK;
            }
            if mods & 2 != 0 {
                mask |= GDK_CONTROL_MASK;
            }
            if mods & 4 != 0 {
                mask |= GDK_SHIFT_MASK;
            }
            if mods & 8 != 0 {
                mask |= GDK_SUPER_MASK;
            }
            if k != 0 {
                gtk_widget_add_accelerator(
                    item,
                    b"activate\0".as_ptr().cast(),
                    accels,
                    k,
                    mask,
                    GTK_ACCEL_VISIBLE,
                );
            }
        }
        g_strfreev(parts);
        i += 1;
    }
    g_strfreev(lines);
    gtk_widget_show_all(root);
    root
}
unsafe extern "C" fn context_destroyed(menu: *mut GtkWidget, data: gpointer) {
    let w = data as *mut SharpiteWindow;
    if (*w).context_menu == menu {
        (*w).context_menu = null_mut();
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_context_menu(id: i32, text: *const std::ffi::c_char) -> i32 {
    let w = lookup(id);
    if w.is_null() {
        return 0;
    }
    if !(*w).context_menu.is_null() {
        gtk_widget_destroy((*w).context_menu);
    }
    let menu = build_menu(id, text, SP_CONTEXT, false, null_mut());
    (*w).context_menu = menu;
    connect!(menu, b"destroy\0", context_destroyed, w, 0);
    connect!(
        menu,
        b"selection-done\0",
        gtk_widget_destroy,
        menu,
        G_CONNECT_SWAPPED
    );
    let anchor = gtk_widget_get_window((*w).window);
    let seat = gdk_display_get_default_seat(gtk_widget_get_display((*w).window));
    let pointer = if seat.is_null() {
        null_mut()
    } else {
        gdk_seat_get_pointer(seat)
    };
    if anchor.is_null() || pointer.is_null() {
        gtk_widget_destroy(menu);
        return 0;
    }
    let mut rect = GdkRectangle {
        x: 0,
        y: 0,
        width: 1,
        height: 1,
    };
    gdk_window_get_device_position(anchor, pointer, &mut rect.x, &mut rect.y, null_mut());
    gtk_menu_popup_at_rect(
        menu.cast(),
        anchor,
        &rect,
        GDK_GRAVITY_SOUTH_WEST,
        GDK_GRAVITY_NORTH_WEST,
        null(),
    );
    1
}
unsafe extern "C" fn popup(icon: *mut GtkStatusIcon, button: u32, time: u32, data: gpointer) {
    gtk_menu_popup(
        data.cast(),
        null_mut(),
        null_mut(),
        Some(gtk_status_icon_position_menu),
        icon.cast(),
        button,
        time,
    );
}
unsafe extern "C" fn tray_changed(icon: *mut GtkStatusIcon, _: *mut GParamSpec, _: gpointer) {
    if QUITTING == 0 {
        emit(
            0,
            if gtk_status_icon_is_embedded(icon) != 0 {
                SP_TRAY_READY
            } else {
                SP_TRAY_LOST
            },
            std::ptr::null(),
            std::ptr::null(),
        );
    }
}

static mut TRAY_ACTIVATION: bool = false;

#[no_mangle]
pub unsafe extern "C" fn sp_tray_activation(enabled: i32) -> i32 {
    if matches!(EVENTS, None) || QUITTING != 0 {
        return 0;
    }
    TRAY_ACTIVATION = enabled != 0;
    status_notifier::set_activation(enabled != 0);
    1
}

unsafe extern "C" fn tray_activated(icon: *mut GtkStatusIcon, _: gpointer) {
    if !TRAY_ACTIVATION || QUITTING != 0 || icon != TRAY || gtk_status_icon_is_embedded(icon) == 0 {
        return;
    }
    let event = gtk_get_current_event();
    let source = if event.is_null() {
        c"unknown"
    } else {
        let kind = gdk_event_get_event_type(event);
        gdk_event_free(event);
        match kind {
            GDK_BUTTON_PRESS | GDK_BUTTON_RELEASE => c"pointer",
            GDK_KEY_PRESS | GDK_KEY_RELEASE => c"keyboard",
            _ => c"unknown",
        }
    };
    emit(0, SP_TRAY_ACTIVATED, source.as_ptr(), c"".as_ptr());
}

#[no_mangle]
pub unsafe extern "C" fn sp_tray_tooltip(tooltip: *const c_char) -> i32 {
    if QUITTING != 0 || tooltip.is_null() || matches!(EVENTS, None) {
        return 0;
    }
    let tooltip = std::ffi::CStr::from_ptr(tooltip);
    if tooltip.to_str().is_err() {
        return 0;
    }
    if g_type_check_instance_is_a(
        gdk_display_get_default().cast(),
        gdk_wayland_display_get_type(),
    ) != 0
    {
        return status_notifier::set_tooltip(tooltip) as i32;
    }
    if TRAY.is_null() {
        return 0;
    }
    gtk_status_icon_set_tooltip_text(
        TRAY,
        if tooltip.is_empty() {
            null()
        } else {
            tooltip.as_ptr()
        },
    );
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_tray(
    tooltip: *const std::ffi::c_char,
    icon_path: *const std::ffi::c_char,
    menu: *const std::ffi::c_char,
) -> i32 {
    if g_type_check_instance_is_a(
        gdk_display_get_default().cast(),
        gdk_wayland_display_get_type(),
    ) != 0
    {
        let text = |value: *const c_char| {
            if value.is_null() {
                c""
            } else {
                std::ffi::CStr::from_ptr(value)
            }
        };
        return status_notifier::update(
            text(tooltip),
            text(icon_path),
            app_icon::current(),
            text(menu),
            TRAY_ACTIVATION,
        );
    }
    if TRAY.is_null() {
        TRAY = gtk_status_icon_new();
        connect!(
            TRAY,
            b"notify::embedded\0",
            tray_changed,
            null_mut::<c_void>(),
            0
        );
        connect!(TRAY, b"activate\0", tray_activated, null_mut::<c_void>(), 0);
    }
    if !icon_path.is_null() && *icon_path != 0 {
        gtk_status_icon_set_from_file(TRAY, icon_path);
    } else if !APP_ICON.is_null() {
        gtk_status_icon_set_from_pixbuf(TRAY, APP_ICON);
    } else {
        gtk_status_icon_set_from_icon_name(TRAY, b"applications-system\0".as_ptr().cast());
    }
    gtk_status_icon_set_tooltip_text(TRAY, tooltip);
    if !TRAY_MENU.is_null() {
        g_signal_handlers_disconnect_matched(
            TRAY.cast(),
            G_SIGNAL_MATCH_FUNC | G_SIGNAL_MATCH_DATA,
            0,
            0,
            null_mut(),
            popup as *const () as gpointer,
            TRAY_MENU.cast(),
        );
        gtk_widget_destroy(TRAY_MENU);
    }
    TRAY_MENU = build_menu(0, menu, SP_MENU, false, null_mut());
    connect!(TRAY, b"popup-menu\0", popup, TRAY_MENU, 0);
    gtk_status_icon_set_visible(TRAY, 1);
    if gtk_status_icon_is_embedded(TRAY) != 0 {
        SP_TRAY_ACTIVE
    } else {
        SP_TRAY_PENDING
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_menu(id: i32, menu: *const std::ffi::c_char) -> i32 {
    let w = lookup(id);
    if w.is_null() {
        return 0;
    }
    let previous = std::mem::replace(&mut (*w).menu, null_mut());
    let hidden = !previous.is_null() && gtk_widget_get_no_show_all(previous) != 0;
    if !previous.is_null() {
        gtk_widget_destroy(previous);
        if lookup(id) != w {
            return 0;
        }
    }
    let old = g_object_get_data((*w).window.cast(), b"sp-menu-accels\0".as_ptr().cast());
    if !old.is_null() {
        gtk_window_remove_accel_group((*w).window.cast(), old.cast());
    }
    let group = gtk_accel_group_new();
    gtk_window_add_accel_group((*w).window.cast(), group);
    g_object_set_data_full(
        (*w).window.cast(),
        b"sp-menu-accels\0".as_ptr().cast(),
        group.cast(),
        Some(g_object_unref),
    );
    let bar = build_menu(id, menu, SP_MENU, true, group);
    connect!(
        bar,
        b"can-activate-accel\0",
        hidden_menu_accel,
        null_mut::<c_void>(),
        0
    );
    if hidden {
        set_menu_bar_visible(bar, 0);
    }
    (*w).menu = bar;
    gtk_box_pack_start((*w).box_.cast(), bar, 0, 0, 0);
    1
}

unsafe extern "C" fn hidden_menu_accel(bar: *mut GtkWidget, _: u32, _: gpointer) -> gboolean {
    // GTK menu items ask their attached menu bar whether they can activate.
    // Keep shortcuts in effect while only the bar is hidden.
    let parent = gtk_widget_get_parent(bar);
    (gtk_widget_get_no_show_all(bar) != 0
        && !parent.is_null()
        && gtk_widget_get_mapped(parent) != 0
        && gtk_widget_is_sensitive(bar) != 0) as gboolean
}

unsafe fn set_menu_bar_visible(menu: *mut GtkWidget, visible: gboolean) {
    gtk_widget_set_no_show_all(menu, (visible == 0) as gboolean);
    gtk_widget_set_visible(menu, visible);
}

#[no_mangle]
pub unsafe extern "C" fn sp_gtk_menu_visible(id: i32) -> i32 {
    let w = lookup(id);
    if w.is_null() || QUITTING != 0 {
        return -1;
    }
    (!(*w).menu.is_null() && gtk_widget_get_visible((*w).menu) != 0) as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_gtk_set_menu_visible(id: i32, visible: i32) -> i32 {
    let w = lookup(id);
    if w.is_null() || QUITTING != 0 || !matches!(visible, 0 | 1) || (*w).menu.is_null() {
        return 0;
    }
    let menu = (*w).menu;
    set_menu_bar_visible(menu, visible);
    (lookup(id) == w && (*w).menu == menu && sp_gtk_menu_visible(id) == visible) as i32
}

unsafe extern "C" fn drop_received(
    _: *mut GtkWidget,
    drag: *mut GdkDragContext,
    _: i32,
    _: i32,
    selection: *mut GtkSelectionData,
    _: u32,
    time: u32,
    data: gpointer,
) {
    let w = data as *mut SharpiteWindow;
    let id = (*w).id;
    let widget = g_object_ref((*w).window.cast()) as *mut GtkWidget;
    let uris = gtk_selection_data_get_uris(selection);
    let mut accepted = false;
    if !uris.is_null() {
        let mut uri = uris;
        while !(*uri).is_null() {
            let mut host = null_mut();
            let path = g_filename_from_uri(*uri, &mut host, null_mut());
            if !path.is_null()
                && (host.is_null()
                    || *host == 0
                    || libc::strcmp(host, b"localhost\0".as_ptr().cast()) == 0)
            {
                let utf8 = g_filename_to_utf8(path, -1, null_mut(), null_mut(), null_mut());
                if !utf8.is_null() && g_path_is_absolute(path) != 0 {
                    emit(id, SP_FILE_DROP, utf8, std::ptr::null());
                    accepted = true;
                }
                g_free(utf8.cast());
            }
            g_free(path.cast());
            g_free(host.cast());
            if lookup(id) != w || (*w).window != widget {
                break;
            }
            uri = uri.add(1);
        }
        g_strfreev(uris);
    }
    gtk_drag_finish(drag, accepted as gboolean, 0, time);
    g_object_unref(widget.cast());
}

pub(super) unsafe fn disconnect_legacy_drop(w: *mut SharpiteWindow) {
    g_signal_handlers_disconnect_matched(
        (*w).surface.cast(), G_SIGNAL_MATCH_FUNC | G_SIGNAL_MATCH_DATA,
        0, 0, null_mut(), drop_received as *const () as gpointer, w.cast(),
    );
}

#[no_mangle]
pub unsafe extern "C" fn sp_extra(id: i32, kind: i32, a: i32, _: *const std::ffi::c_char) -> i32 {
    let w = lookup(id);
    if w.is_null() {
        return 0;
    }
    match kind {
        SP_IGNORE_CURSOR_EVENTS => {
            if a != 0 && a != 1 {
                return 0;
            }
            let display = gtk_widget_get_display((*w).window);
            // Both GDK X11 and Wayland support an empty input region.
            // GTK's Wayland focus hooks are separate and do not support this.
            if gdk_display_supports_input_shapes(display) == 0
                || (a != 0 && gtk_window_get_decorated((*w).window.cast()) != 0)
            {
                return 0;
            }
            let window = gtk_widget_get_window((*w).window);
            if window.is_null() {
                return 0;
            }
            let region = if a != 0 {
                cairo_region_create()
            } else {
                null_mut()
            };
            if !region.is_null() && cairo_region_status(region) != CAIRO_STATUS_SUCCESS {
                cairo_region_destroy(region);
                return 0;
            }
            gtk_widget_input_shape_combine_region((*w).window, region);
            // A Wayland surface's input region takes effect on its next commit.
            gtk_widget_queue_draw((*w).window);
            if !region.is_null() {
                cairo_region_destroy(region);
            }
            1
        }
        SP_FOCUSABLE => {
            if (a != 0 && a != 1)
                || g_type_check_instance_is_a(
                    gtk_widget_get_display((*w).window).cast(),
                    gdk_x11_display_get_type(),
                ) == 0
            {
                return 0;
            }
            gtk_window_set_accept_focus((*w).window.cast(), a);
            gtk_window_set_focus_on_map((*w).window.cast(), a);
            1
        }
        SP_VISIBLE_ON_ALL_WORKSPACES => {
            let widget = (*w).window;
            if !matches!(a, 0 | 1)
                || g_type_check_instance_is_a(
                    gtk_widget_get_display(widget).cast(),
                    gdk_x11_display_get_type(),
                ) == 0
                || gdk_x11_screen_supports_net_wm_hint(
                    gtk_widget_get_screen(widget),
                    gdk_atom_intern_static_string(c"_NET_WM_DESKTOP".as_ptr()),
                ) == 0
            {
                return 0;
            }
            if a == 1 {
                gtk_window_stick(widget.cast());
            } else {
                gtk_window_unstick(widget.cast());
            }
            1
        }
        SP_TASKBAR_VISIBILITY => {
            let widget = (*w).window;
            if !matches!(a, 0 | 1)
                || g_type_check_instance_is_a(
                    gtk_widget_get_display(widget).cast(),
                    gdk_x11_display_get_type(),
                ) == 0
                || gdk_x11_screen_supports_net_wm_hint(
                    gtk_widget_get_screen(widget),
                    gdk_atom_intern_static_string(c"_NET_WM_STATE_SKIP_TASKBAR".as_ptr()),
                ) == 0
            {
                return 0;
            }
            gtk_window_set_skip_taskbar_hint(widget.cast(), 1 - a);
            (gtk_window_get_skip_taskbar_hint(widget.cast()) == 1 - a) as i32
        }
        SP_OWNER => {
            let owner = if a != 0 { lookup(a) } else { null_mut() };
            if a != 0 && (owner.is_null() || owner == w) {
                return 0;
            }
            let parent = if owner.is_null() {
                null_mut()
            } else {
                (*owner).window.cast()
            };
            gtk_window_set_transient_for((*w).window.cast(), parent);
            (gtk_window_get_transient_for((*w).window.cast()) == parent) as i32
        }
        SP_TITLE_BAR_THEME => set_title_bar_theme(w, a),
        SP_DROPS => {
            if super::file_drag::set_drops(w, a != 0) { return 1; }
            disconnect_legacy_drop(w);
            if a != 0 {
                let mut target = GtkTargetEntry {
                    target: b"text/uri-list\0".as_ptr().cast_mut().cast(),
                    flags: 0,
                    info: 0,
                };
                gtk_drag_dest_set(
                    (*w).surface,
                    GTK_DEST_DEFAULT_ALL,
                    &mut target,
                    1,
                    GDK_ACTION_COPY,
                );
                connect!((*w).surface, b"drag-data-received\0", drop_received, w, 0);
            } else {
                gtk_drag_dest_unset((*w).surface);
            }
            1
        }
        SP_FLASH => {
            gtk_window_set_urgency_hint((*w).window.cast(), (a != 0) as gboolean);
            1
        }
        SP_DEVTOOLS => {
            if (*w).view.is_null() {
                return 0;
            }
            webkit_settings_set_enable_developer_extras(webkit_web_view_get_settings((*w).view), 1);
            let inspector = webkit_web_view_get_inspector((*w).view);
            if a != 0 {
                webkit_web_inspector_show(inspector);
            } else {
                webkit_web_inspector_close(inspector);
            }
            1
        }
        SP_CLEAR_DATA => {
            if (*w).view.is_null() {
                return 0;
            }
            let mut types = 0;
            if a & 1 != 0 {
                types |= WEBKIT_WEBSITE_DATA_MEMORY_CACHE | WEBKIT_WEBSITE_DATA_DISK_CACHE;
            }
            if a & 2 != 0 {
                types |= WEBKIT_WEBSITE_DATA_COOKIES;
            }
            if types == 0 || a & !3 != 0 {
                return 0;
            }
            webkit_website_data_manager_clear(
                webkit_web_context_get_website_data_manager(webkit_web_view_get_context((*w).view)),
                types,
                0,
                null_mut(),
                None,
                null_mut(),
            );
            1
        }
        _ => 0,
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_use_hotkey_portal(app_id: *const std::ffi::c_char) -> i32 {
    let display = gdk_display_get_default();
    if matches!(EVENTS, None) || display.is_null() || QUITTING != 0 {
        return 0;
    }
    PORTAL_HOTKEYS_SELECTED =
        g_type_check_instance_is_a(display.cast(), gdk_wayland_display_get_type());
    if g_type_check_instance_is_a(display.cast(), gdk_x11_display_get_type()) != 0 {
        PORTAL_HOTKEYS_SELECTED = is_xwayland(display);
    }
    if PORTAL_HOTKEYS_SELECTED != 0 {
        configure_portal_hotkeys(app_id);
    }
    PORTAL_HOTKEYS_SELECTED
}
#[no_mangle]
pub unsafe extern "C" fn sp_hotkey(
    index: i32,
    modifiers: i32,
    key: *const std::ffi::c_char,
) -> i32 {
    if PORTAL_HOTKEYS_SELECTED != 0 {
        if key.is_null() {
            remove_portal_hotkey(index)
        } else {
            start_portal_hotkey(index, modifiers, key)
        }
    } else {
        set_hotkey(index, modifiers, key)
    }
}
