use super::*;

static mut RUNTIME_ICON: *mut GdkPixbuf = null_mut();
const WINDOW_ICON_OVERRIDE: &std::ffi::CStr = c"sharpite-window-icon-override";

pub(super) unsafe fn current() -> *mut GdkPixbuf {
    if RUNTIME_ICON.is_null() {
        APP_ICON
    } else {
        RUNTIME_ICON
    }
}

unsafe fn load_png_file(path: *const c_char) -> *mut GdkPixbuf {
    if g_path_is_absolute(path) == 0 {
        return null_mut();
    }
    let ext = libc::strrchr(path, b'.' as i32);
    if ext.is_null() || g_ascii_strcasecmp(ext, c".png".as_ptr()) != 0 {
        return null_mut();
    }
    gdk_pixbuf_new_from_file(path, null_mut())
}

unsafe fn is_current_window(id: i32, widget: *mut GtkWidget) -> bool {
    let window = lookup(id);
    !window.is_null() && (*window).window == widget && gtk_widget_in_destruction(widget) == 0
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_icon_file(id: i32, path: *const c_char) -> i32 {
    let window = lookup(id);
    if QUITTING != 0 || window.is_null() || gtk_widget_in_destruction((*window).window) != 0 {
        return 0;
    }
    let explicit = !path.is_null();
    let icon = if explicit {
        let icon = load_png_file(path);
        if icon.is_null() {
            return 0;
        }
        icon
    } else {
        let icon = current();
        if !icon.is_null() {
            g_object_ref(icon.cast());
        }
        icon
    };
    let widget = (*window).window;
    g_object_ref(widget.cast());
    // GTK owns the applied pixbuf. The marker must be visible to any nested
    // app or window icon change from a notify::icon handler.
    g_object_set_data(
        widget.cast(),
        WINDOW_ICON_OVERRIDE.as_ptr(),
        explicit as usize as gpointer,
    );
    gtk_window_set_icon(widget.cast(), icon);
    let alive = is_current_window(id, widget) && QUITTING == 0;
    if !icon.is_null() {
        g_object_unref(icon.cast());
    }
    g_object_unref(widget.cast());
    alive as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_runtime_app_icon_file(path: *const c_char) -> i32 {
    if QUITTING != 0 {
        return 0;
    }
    let icon = if path.is_null() {
        null_mut()
    } else {
        let icon = load_png_file(path);
        if icon.is_null() {
            return 0;
        }
        icon
    };
    let previous = RUNTIME_ICON;
    RUNTIME_ICON = icon;
    // Keep windows alive across GTK notifications without borrowing the map.
    let mut widgets = Vec::new();
    if !WINDOWS.is_null() {
        let values = g_hash_table_get_values(WINDOWS);
        let mut item = values;
        while !item.is_null() {
            let window = (*item).data.cast::<SharpiteWindow>();
            widgets.push((
                (*window).id,
                g_object_ref((*window).window.cast()).cast::<GtkWidget>(),
            ));
            item = (*item).next;
        }
        g_list_free(values);
    }
    let selected = current();
    if !selected.is_null() {
        g_object_ref(selected.cast());
    }
    for (id, widget) in widgets {
        if QUITTING == 0
            && current() == selected
            && is_current_window(id, widget)
            && g_object_get_data(widget.cast(), WINDOW_ICON_OVERRIDE.as_ptr()).is_null()
        {
            gtk_window_set_icon(widget.cast(), selected);
        }
        g_object_unref(widget.cast());
    }
    if !selected.is_null() {
        g_object_unref(selected.cast());
    }
    if !previous.is_null() {
        g_object_unref(previous.cast());
    }
    1
}

pub(super) unsafe fn cleanup() {
    if !RUNTIME_ICON.is_null() {
        g_object_unref(RUNTIME_ICON.cast());
        RUNTIME_ICON = null_mut();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        ffi::CString,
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

    #[derive(Default)]
    struct NestedReset {
        called: bool,
        result: i32,
    }

    unsafe extern "C" fn reset_from_icon_notification(
        _: *mut GObject,
        _: *mut GParamSpec,
        data: gpointer,
    ) {
        let state = &mut *data.cast::<NestedReset>();
        if !state.called {
            state.called = true;
            state.result = sp_runtime_app_icon_file(std::ptr::null());
        }
    }

    struct NestedPeerReplacement {
        original_widgets: [*mut GtkWidget; 2],
        removed: i32,
        reopened: i32,
    }

    unsafe extern "C" fn replace_peer_from_icon_notification(
        window: *mut GObject,
        _: *mut GParamSpec,
        data: gpointer,
    ) {
        let state = data.cast::<NestedPeerReplacement>();
        if (*state).removed != 0 {
            return;
        }
        let victim = usize::from(window == (*state).original_widgets[0].cast());
        let id = victim as i32 + 2;
        let widget = (*state).original_widgets[victim];
        (*state).removed = id;
        gtk_widget_destroy(widget);
        (*state).reopened = open_window(id);
    }

    unsafe fn open_window(id: i32) -> i32 {
        window::sp_create_window(
            id,
            c"App icon fixture".as_ptr(),
            160,
            120,
            c"about:blank".as_ptr(),
            c"".as_ptr(),
            0,
            0,
            c"".as_ptr(),
            0,
        )
    }

    #[test]
    #[ignore = "requires an isolated graphical Linux session"]
    fn app_icon_updates_existing_and_future_windows_and_restores_startup() {
        unsafe {
            assert_eq!(
                std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
                Ok("1")
            );
            let first = CString::new(std::env::var("SHARPITE_TEST_INITIAL_ICON").unwrap()).unwrap();
            let replacement =
                CString::new(std::env::var("SHARPITE_TEST_REPLACEMENT_ICON").unwrap()).unwrap();
            assert_eq!(window::sp_chromium_mode(), 1);
            assert_eq!(window::sp_init(Some(event), Some(asset), Some(upload)), 1);
            assert_eq!(window::sp_app_icon_file(first.as_ptr()), 1);
            let initial = APP_ICON;
            assert!(!initial.is_null());
            let open = |id| assert_eq!(open_window(id), 1);
            let icon = |id| gtk_window_get_icon((*lookup(id)).window.cast());
            open(1);
            open(2);
            assert_eq!(icon(1), initial);
            assert_eq!(icon(2), initial);
            assert_eq!(sp_runtime_app_icon_file(replacement.as_ptr()), 1);
            let changed = current();
            assert!(!changed.is_null() && changed != initial);
            assert_eq!(icon(1), changed);
            assert_eq!(icon(2), changed);
            let startup = APP_ICON;
            assert_eq!(startup, initial);
            assert_eq!(
                sp_runtime_app_icon_file(c"/missing-app-icon.png".as_ptr()),
                0
            );
            assert_eq!(current(), changed);
            assert_eq!(icon(1), changed);
            open(3);
            assert_eq!(icon(3), changed);
            assert_eq!(sp_runtime_app_icon_file(std::ptr::null()), 1);
            assert_eq!(current(), initial);
            for id in 1..=3 {
                assert_eq!(icon(id), initial);
            }
            let mut nested = NestedReset::default();
            let first_window = (*lookup(1)).window;
            let handler = g_signal_connect_data(
                first_window.cast(),
                c"notify::icon".as_ptr(),
                Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                    reset_from_icon_notification as *const (),
                )),
                (&mut nested as *mut NestedReset).cast(),
                None,
                0,
            );
            assert_ne!(handler, 0);
            assert_eq!(sp_runtime_app_icon_file(replacement.as_ptr()), 1);
            g_signal_handler_disconnect(first_window.cast(), handler);
            assert!(
                nested.called && nested.result == 1,
                "nested reset did not run"
            );
            assert_eq!(current(), initial);
            for id in 1..=3 {
                assert_eq!(icon(id), initial, "outer update overwrote nested reset");
            }

            assert_eq!(sp_window_icon_file(1, replacement.as_ptr()), 1);
            let explicit = icon(1);
            assert!(!explicit.is_null() && explicit != initial);
            assert_eq!(icon(2), initial);
            assert_eq!(icon(3), initial);
            assert_eq!(
                sp_window_icon_file(1, c"/missing-window-icon.png".as_ptr()),
                0
            );
            assert_eq!(sp_window_icon_file(1, c"relative.png".as_ptr()), 0);
            assert_eq!(icon(1), explicit);

            // The first inherited window to change replaces its peer before
            // that peer can consume the old snapshot.
            let mut peer = NestedPeerReplacement {
                original_widgets: [2, 3].map(|id| g_object_ref((*lookup(id)).window.cast()).cast()),
                removed: 0,
                reopened: 0,
            };
            let handlers = peer.original_widgets.map(|widget| {
                g_signal_connect_data(
                    widget.cast(),
                    c"notify::icon".as_ptr(),
                    Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                        replace_peer_from_icon_notification as *const (),
                    )),
                    (&mut peer as *mut NestedPeerReplacement).cast(),
                    None,
                    0,
                )
            });
            let result = sp_runtime_app_icon_file(replacement.as_ptr());
            let victim_skipped = (2..=3).contains(&peer.removed)
                && gtk_window_get_icon(peer.original_widgets[(peer.removed - 2) as usize].cast())
                    != current();
            for (widget, handler) in peer.original_widgets.into_iter().zip(handlers) {
                if g_signal_handler_is_connected(widget.cast(), handler) != 0 {
                    g_signal_handler_disconnect(widget.cast(), handler);
                }
                g_object_unref(widget.cast());
            }
            assert_eq!(result, 1);
            assert!(victim_skipped && peer.reopened == 1);
            assert_eq!(icon(1), explicit);
            assert_eq!(icon(2), current());
            assert_eq!(icon(3), current());
            assert_ne!(explicit, current());
            assert_eq!(sp_runtime_app_icon_file(null_mut()), 1);
            assert_eq!(icon(1), explicit);
            assert_eq!(icon(2), initial);
            assert_eq!(icon(3), initial);
            assert_eq!(sp_runtime_app_icon_file(replacement.as_ptr()), 1);

            let mut weak_icon = explicit.cast::<c_void>();
            g_object_add_weak_pointer(explicit.cast(), &mut weak_icon);
            let reset = sp_window_icon_file(1, null_mut());
            let released = weak_icon.is_null();
            if !released {
                g_object_remove_weak_pointer(weak_icon.cast(), &mut weak_icon);
            }
            assert_eq!(reset, 1);
            assert!(released, "GTK kept the retired per-window pixbuf");
            assert_eq!(icon(1), current());
            assert_eq!(sp_runtime_app_icon_file(null_mut()), 1);
            for id in 1..=3 {
                assert_eq!(icon(id), initial);
            }

            for id in 1..=3 {
                window::sp_close(id);
            }
            let deadline = Instant::now() + Duration::from_secs(5);
            while (1..=3).any(|id| !lookup(id).is_null()) {
                g_main_context_iteration(null_mut(), 0);
                assert!(Instant::now() < deadline, "windows did not close");
            }
            assert_eq!(sp_window_icon_file(1, replacement.as_ptr()), 0);
            window::sp_quit();
            while g_main_context_iteration(null_mut(), 0) != 0 {}
            assert!(APP_ICON.is_null() && RUNTIME_ICON.is_null());
            println!("PASS: GTK app icon replacement, failure retention, future window and startup restore");
            println!("PASS: GTK per-window icon override, reset, and peer replacement during icon notification");
        }
    }
}
