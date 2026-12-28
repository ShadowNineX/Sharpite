use super::*;
use std::cell::Cell;

const PRESS_KEY: &std::ffi::CStr = c"sharpite-resize-press";

struct Press {
    device: *mut GdkDevice,
    x: i32,
    y: i32,
    time: u32,
}

impl Drop for Press {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.device.cast()) };
    }
}

struct Tracker {
    gesture: *mut GtkGesture,
    press: Cell<Option<Press>>,
}

unsafe extern "C" fn pressed(gesture: *mut GtkGesture, _: i32, _: f64, _: f64, data: gpointer) {
    let tracker = &*data.cast::<Tracker>();
    tracker.press.set(None);
    let event = gtk_gesture_get_last_event(gesture, null_mut());
    if event.is_null() || (*event).any.send_event != 0 || (*event).type_ != GDK_BUTTON_PRESS {
        return;
    }
    let event = &(*event).button;
    let widget = gtk_event_controller_get_widget(gesture.cast());
    let surface = gtk_widget_get_window(widget);
    if event.button != 1
        || event.device.is_null()
        || event.time == GDK_CURRENT_TIME
        || surface.is_null()
        || event.window.is_null()
        || gdk_window_get_toplevel(event.window) != surface
    {
        return;
    }
    tracker.press.set(Some(Press {
        device: g_object_ref(event.device.cast()).cast(),
        x: event.x_root as i32,
        y: event.y_root as i32,
        time: event.time,
    }));
}

unsafe extern "C" fn ended(_: *mut GtkGesture, _: *mut GdkEventSequence, data: gpointer) {
    (*data.cast::<Tracker>()).press.set(None);
}

unsafe extern "C" fn free_tracker(data: gpointer) {
    let tracker = Box::from_raw(data.cast::<Tracker>());
    g_signal_handlers_disconnect_matched(
        tracker.gesture.cast(),
        G_SIGNAL_MATCH_DATA,
        0,
        0,
        null_mut(),
        null_mut(),
        data,
    );
    g_object_unref(tracker.gesture.cast());
}

pub(super) unsafe fn track_press(window: *mut SharpiteWindow) {
    let widget = (*window).window;
    let gesture = gtk_gesture_multi_press_new(widget);
    let tracker = Box::into_raw(Box::new(Tracker {
        gesture,
        press: Cell::new(None),
    }));
    g_object_set_data_full(
        widget.cast(),
        PRESS_KEY.as_ptr(),
        tracker.cast(),
        Some(free_tracker),
    );
    gtk_gesture_single_set_button(gesture.cast(), 1);
    // Observe the press before the webview handles it without claiming its sequence.
    gtk_event_controller_set_propagation_phase(gesture.cast(), GTK_PHASE_CAPTURE);
    g_signal_connect_data(
        gesture.cast(),
        c"pressed".as_ptr(),
        Some(std::mem::transmute::<
            unsafe extern "C" fn(*mut GtkGesture, i32, f64, f64, gpointer),
            unsafe extern "C" fn(),
        >(pressed)),
        tracker.cast(),
        None,
        0,
    );
    for signal in [c"end", c"cancel"] {
        g_signal_connect_data(
            gesture.cast(),
            signal.as_ptr(),
            Some(std::mem::transmute::<
                unsafe extern "C" fn(*mut GtkGesture, *mut GdkEventSequence, gpointer),
                unsafe extern "C" fn(),
            >(ended)),
            tracker.cast(),
            None,
            0,
        );
    }
}

fn direction(edges: i32) -> Option<GdkWindowEdge> {
    match edges {
        1 => Some(GDK_WINDOW_EDGE_WEST),
        2 => Some(GDK_WINDOW_EDGE_EAST),
        4 => Some(GDK_WINDOW_EDGE_NORTH),
        5 => Some(GDK_WINDOW_EDGE_NORTH_WEST),
        6 => Some(GDK_WINDOW_EDGE_NORTH_EAST),
        8 => Some(GDK_WINDOW_EDGE_SOUTH),
        9 => Some(GDK_WINDOW_EDGE_SOUTH_WEST),
        10 => Some(GDK_WINDOW_EDGE_SOUTH_EAST),
        _ => None,
    }
}

unsafe fn resizable_surface(widget: *mut GtkWidget) -> Option<*mut GdkWindow> {
    if gtk_widget_get_mapped(widget) == 0
        || gtk_widget_is_sensitive(widget) == 0
        || gtk_window_get_resizable(widget.cast()) == 0
    {
        return None;
    }
    let surface = gtk_widget_get_window(widget);
    if surface.is_null()
        || gdk_window_is_destroyed(surface) != 0
        || gdk_window_get_state(surface)
            & (GDK_WINDOW_STATE_FULLSCREEN
                | GDK_WINDOW_STATE_MAXIMIZED
                | GDK_WINDOW_STATE_ICONIFIED)
            != 0
    {
        return None;
    }
    Some(surface)
}

/// Submits a resize for a native primary-button press owned by this window.
#[no_mangle]
pub unsafe extern "C" fn sp_window_start_resize_drag(id: i32, edges: i32) -> i32 {
    let Some(edge) = direction(edges) else {
        return 0;
    };
    let window = lookup(id);
    if window.is_null() || QUITTING != 0 {
        return 0;
    }
    let widget = (*window).window;
    let Some(surface) = resizable_surface(widget) else {
        return 0;
    };
    let tracker = g_object_get_data(widget.cast(), PRESS_KEY.as_ptr()).cast::<Tracker>();
    let Some(press) = tracker.as_ref().and_then(|tracker| tracker.press.take()) else {
        return 0;
    };
    if gdk_device_get_seat(press.device).is_null() {
        return 0;
    }
    let under = gdk_device_get_window_at_position(press.device, null_mut(), null_mut());
    if under.is_null() || gdk_window_get_toplevel(under) != surface {
        return 0;
    }
    let mut state = 0;
    gdk_device_get_state(press.device, surface, null_mut(), &mut state);
    if state & GDK_BUTTON1_MASK == 0 {
        return 0;
    }
    // The compositor takes the pointer grab and may receive the release itself.
    g_object_ref(widget.cast());
    g_object_ref(surface.cast());
    gtk_event_controller_reset((*tracker).gesture.cast());
    let live = QUITTING == 0
        && lookup(id) == window
        && (*window).window == widget
        && resizable_surface(widget) == Some(surface);
    if live {
        gdk_window_begin_resize_drag_for_device(
            surface,
            edge,
            press.device,
            1,
            press.x,
            press.y,
            press.time,
        );
    }
    g_object_unref(surface.cast());
    g_object_unref(widget.cast());
    live as i32
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resize_direction_accepts_only_single_edges_and_corners() {
        assert_eq!(
            (0..=16)
                .filter(|edge| direction(*edge).is_some())
                .collect::<Vec<_>>(),
            [1, 2, 4, 5, 6, 8, 9, 10]
        );
        assert_eq!(direction(5), Some(GDK_WINDOW_EDGE_NORTH_WEST));
        assert_eq!(direction(10), Some(GDK_WINDOW_EDGE_SOUTH_EAST));
        assert_eq!(direction(-1), None);
    }

    #[cfg(feature = "linux-fixtures")]
    mod x11 {
        use super::*;
        use crate::linux::window::{sp_chromium_mode, sp_close, sp_create_window, sp_init};
        use std::{
            ptr::null,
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

        unsafe fn pump() {
            let until = Instant::now() + Duration::from_millis(100);
            while Instant::now() < until {
                while g_main_context_iteration(null_mut(), 0) != 0 {}
                std::thread::sleep(Duration::from_millis(2));
            }
        }

        unsafe fn geometry(widget: *mut GtkWidget) -> (i32, i32, i32, i32) {
            let surface = gtk_widget_get_window(widget);
            let (mut x, mut y, mut width, mut height) = (0, 0, 0, 0);
            gdk_window_get_origin(surface, &mut x, &mut y);
            gtk_window_get_size(widget.cast(), &mut width, &mut height);
            (x, y, width, height)
        }

        unsafe fn motion(display: *mut Display, x: i32, y: i32) {
            assert_ne!(
                XTestFakeMotionEvent(display, XDefaultScreen(display), x, y, 0),
                0
            );
            XSync(display, 0);
            pump();
        }

        unsafe fn button(display: *mut Display, pressed: bool) {
            assert_ne!(XTestFakeButtonEvent(display, 1, pressed as i32, 0), 0);
            XSync(display, 0);
            pump();
        }

        #[test]
        #[ignore = "requires a private Xvfb display with XTEST and Openbox"]
        fn gtk_x11_resize_drag_tracks_genuine_owned_press_and_direction() {
            let display_name = std::env::var("DISPLAY").expect("private X11 display");
            assert_eq!(
                std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
                Ok("1")
            );
            assert_eq!(
                std::env::var("SHARPITE_HOTKEY_TEST_DISPLAY").as_deref(),
                Ok(display_name.as_str())
            );
            unsafe {
                if std::env::var("SHARPITE_RESIZE_TEST_SYSTEM").as_deref() != Ok("1") {
                    assert_eq!(sp_chromium_mode(), 1);
                }
                assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
                for (id, x) in [(1, 200), (2, 720)] {
                    assert_eq!(
                        sp_create_window(
                            id,
                            c"Sharpite native resize fixture".as_ptr(),
                            300,
                            240,
                            c"about:blank".as_ptr(),
                            c"".as_ptr(),
                            0,
                            0,
                            null(),
                            0,
                        ),
                        1
                    );
                    let widget = (*lookup(id)).window;
                    gtk_window_set_decorated(widget.cast(), 0);
                    gtk_window_move(widget.cast(), x, 280);
                }
                pump();
                let widget = (*lookup(1)).window;
                let display = gtk_widget_get_display(widget);
                assert_ne!(
                    g_type_check_instance_is_a(display.cast(), gdk_x11_display_get_type()),
                    0
                );
                let x11 = gdk_x11_display_get_xdisplay(display);

                let (x, y, width, height) = geometry(widget);
                let (start_x, start_y) = (x + width - 18, y + height - 18);
                motion(x11, start_x, start_y);
                assert_eq!(sp_window_start_resize_drag(1, 10), 0);
                button(x11, true);
                assert_eq!(gtk_get_current_event_time(), GDK_CURRENT_TIME);
                assert_eq!(sp_window_start_resize_drag(2, 10), 0);
                assert_eq!(sp_window_start_resize_drag(1, 3), 0);
                assert_eq!(sp_window_start_resize_drag(1, 10), 1);
                assert_eq!(sp_window_start_resize_drag(1, 10), 0);
                pump();
                motion(x11, start_x + 90, start_y + 65);
                button(x11, false);
                let (right_x, right_y, wider, taller) = geometry(widget);
                assert_eq!((right_x, right_y), (x, y));
                assert_eq!((wider - width, taller - height), (90, 65));

                motion(x11, x + 20, y + 20);
                button(x11, true);
                assert_eq!(sp_window_start_resize_drag(1, 1), 1);
                pump();
                motion(x11, x - 35, y + 48);
                button(x11, false);
                assert_eq!(geometry(widget), (x - 55, y, wider + 55, taller));
                assert_eq!(sp_window_start_resize_drag(1, 1), 0);

                motion(x11, x + 25, y + 30);
                button(x11, true);
                gtk_window_set_resizable(widget.cast(), 0);
                assert_eq!(sp_window_start_resize_drag(1, 2), 0);
                gtk_window_set_resizable(widget.cast(), 1);
                gtk_widget_set_sensitive(widget, 0);
                assert_eq!(sp_window_start_resize_drag(1, 2), 0);
                gtk_widget_set_sensitive(widget, 1);
                button(x11, false);

                for fullscreen in [false, true] {
                    if fullscreen {
                        gtk_window_fullscreen(widget.cast());
                    } else {
                        gtk_window_maximize(widget.cast());
                    }
                    pump();
                    let state = if fullscreen {
                        GDK_WINDOW_STATE_FULLSCREEN
                    } else {
                        GDK_WINDOW_STATE_MAXIMIZED
                    };
                    assert_ne!(
                        gdk_window_get_state(gtk_widget_get_window(widget)) & state,
                        0
                    );
                    motion(x11, x + 25, y + 30);
                    button(x11, true);
                    assert_eq!(sp_window_start_resize_drag(1, 2), 0);
                    button(x11, false);
                    if fullscreen {
                        gtk_window_unfullscreen(widget.cast());
                    } else {
                        gtk_window_unmaximize(widget.cast());
                    }
                    pump();
                }
                gtk_widget_hide(widget);
                assert_eq!(sp_window_start_resize_drag(1, 2), 0);
                sp_close(1);
                sp_close(2);
                pump();
                assert!(lookup(1).is_null());
                assert_eq!(sp_window_start_resize_drag(1, 2), 0);
                println!("PASS: GTK X11 real press drives native edge and corner resize and rejects ineligible windows");
            }
        }
    }
}
