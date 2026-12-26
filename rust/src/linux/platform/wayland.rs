//! GTK owns the surface. The sandboxed Chromium process receives only logical
//! coordinates and pixels, never pointers to compositor resources.
#![allow(non_upper_case_globals)]
use super::*;

#[no_mangle]
pub unsafe extern "C" fn sp_chromium_wayland() -> i32 {
    let display = gdk_display_get_default();
    (CHROMIUM != 0
        && !display.is_null()
        && g_type_check_instance_is_a(display.cast(), gdk_wayland_display_get_type()) != 0)
        as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_chromium_scale(id: i32) -> i32 {
    let w = lookup(id);
    if !w.is_null() && sp_chromium_wayland() != 0 {
        gtk_widget_get_scale_factor((*w).surface).max(1)
    } else {
        1
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_chromium_paint(
    id: i32,
    fw: i32,
    fh: i32,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    bytes: *const c_void,
    length: i32,
) -> i32 {
    let w = lookup(id);
    if w.is_null()
        || sp_chromium_wayland() == 0
        || bytes.is_null()
        || fw <= 0
        || fh <= 0
        || i64::from(fw) * i64::from(fh) > 64 * 1024 * 1024
        || width <= 0
        || height <= 0
        || x < 0
        || y < 0
        || x > fw - width
        || y > fh - height
        || i64::from(width) * i64::from(height) * 4 != i64::from(length)
        || length > 64 * 1024 * 1024
    {
        return 0;
    }
    let old = (*w).pixels;
    if old.is_null()
        || cairo_image_surface_get_width(old) != fw
        || cairo_image_surface_get_height(old) != fh
    {
        let image = cairo_image_surface_create(CAIRO_FORMAT_ARGB32, fw, fh);
        if cairo_surface_status(image) != CAIRO_STATUS_SUCCESS {
            cairo_surface_destroy(image);
            return 0;
        }
        if !old.is_null() {
            cairo_surface_destroy(old)
        }
        (*w).pixels = image;
    }
    let pixels = (*w).pixels;
    let scale = sp_chromium_scale(id);
    cairo_surface_set_device_scale(pixels, scale.into(), scale.into());
    cairo_surface_flush(pixels);
    let stride = cairo_image_surface_get_stride(pixels) as usize;
    let dst = cairo_image_surface_get_data(pixels);
    let row_size = width as usize * 4;
    for row in 0..height as usize {
        std::ptr::copy_nonoverlapping(
            bytes.cast::<u8>().add(row * row_size),
            dst.add((y as usize + row) * stride + x as usize * 4),
            row_size,
        );
    }
    cairo_surface_mark_dirty_rectangle(pixels, x, y, width, height);
    gtk_widget_queue_draw_area(
        (*w).surface,
        x / scale,
        y / scale,
        (x + width + scale - 1) / scale - x / scale,
        (y + height + scale - 1) / scale - y / scale,
    );
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_chromium_cursor(id: i32, name: *const c_char) {
    let w = lookup(id);
    if w.is_null() || sp_chromium_wayland() == 0 || name.is_null() {
        return;
    }
    let surface = gtk_widget_get_window((*w).surface);
    if surface.is_null() {
        return;
    }
    let cursor = gdk_cursor_new_from_name(gdk_window_get_display(surface), name);
    gdk_window_set_cursor(surface, cursor);
    if !cursor.is_null() {
        g_object_unref(cursor.cast())
    }
}

unsafe extern "C" fn paint_surface(
    _: *mut GtkWidget,
    cr: *mut cairo_t,
    data: gpointer,
) -> gboolean {
    let pixels = (*data.cast::<SharpiteWindow>()).pixels;
    if !pixels.is_null() {
        cairo_set_source_surface(cr, pixels, 0., 0.);
        cairo_paint(cr);
    }
    1
}

unsafe extern "C" fn scale_changed(_: *mut GtkWidget, _: *mut GParamSpec, data: gpointer) {
    emit(
        (*data.cast::<SharpiteWindow>()).id,
        SP_WINDOW_CHANGED,
        null(),
        null(),
    );
}

fn cef_modifiers(state: u32) -> i32 {
    [
        GDK_LOCK_MASK,
        GDK_SHIFT_MASK,
        GDK_CONTROL_MASK,
        GDK_MOD1_MASK,
        GDK_BUTTON1_MASK,
        GDK_BUTTON2_MASK,
        GDK_BUTTON3_MASK,
        GDK_SUPER_MASK,
    ]
    .iter()
    .enumerate()
    .fold(0, |mask, (bit, flag)| {
        mask | (((state & flag != 0) as i32) << bit)
    })
}

unsafe fn send(id: i32, kind: i32, x: i32, y: i32, state: u32, a: i32, b: i32) {
    let flags = cef_modifiers(state);
    let msg = CString::new(format!("{kind} {x} {y} {flags} {a} {b}")).unwrap();
    emit(id, SP_CHROMIUM_INPUT, msg.as_ptr(), null());
}

unsafe fn virtual_key(key: u32) -> u32 {
    let upper = gdk_keyval_to_upper(key);
    if (65..=90).contains(&upper) || (48..=57).contains(&upper) {
        return upper;
    }
    match key {
        GDK_KEY_F1..=GDK_KEY_F24 => 112 + key - GDK_KEY_F1,
        GDK_KEY_KP_0..=GDK_KEY_KP_9 => 96 + key - GDK_KEY_KP_0,
        GDK_KEY_BackSpace => 8,
        GDK_KEY_ISO_Left_Tab | GDK_KEY_Tab => 9,
        GDK_KEY_KP_Enter | GDK_KEY_Return => 13,
        GDK_KEY_Shift_L | GDK_KEY_Shift_R => 16,
        GDK_KEY_Control_L | GDK_KEY_Control_R => 17,
        GDK_KEY_Alt_L | GDK_KEY_Alt_R => 18,
        GDK_KEY_Escape => 27,
        GDK_KEY_space => 32,
        GDK_KEY_Page_Up => 33,
        GDK_KEY_Page_Down => 34,
        GDK_KEY_End => 35,
        GDK_KEY_Home => 36,
        GDK_KEY_Left => 37,
        GDK_KEY_Up => 38,
        GDK_KEY_Right => 39,
        GDK_KEY_Down => 40,
        GDK_KEY_Insert => 45,
        GDK_KEY_Delete => 46,
        GDK_KEY_semicolon | GDK_KEY_colon => 186,
        GDK_KEY_equal | GDK_KEY_plus => 187,
        GDK_KEY_comma | GDK_KEY_less => 188,
        GDK_KEY_minus | GDK_KEY_underscore => 189,
        GDK_KEY_period | GDK_KEY_greater => 190,
        GDK_KEY_slash | GDK_KEY_question => 191,
        GDK_KEY_grave | GDK_KEY_asciitilde => 192,
        GDK_KEY_bracketleft | GDK_KEY_braceleft => 219,
        GDK_KEY_backslash | GDK_KEY_bar => 220,
        GDK_KEY_bracketright | GDK_KEY_braceright => 221,
        GDK_KEY_apostrophe | GDK_KEY_quotedbl => 222,
        _ => 0,
    }
}

unsafe extern "C" fn commit_text(_: *mut GtkIMContext, text: *const c_char, data: gpointer) {
    if text.is_null() || *text == 0 {
        return;
    }
    let mut msg = b"10 ".to_vec();
    msg.extend_from_slice(CStr::from_ptr(text).to_bytes_with_nul());
    emit(
        (*data.cast::<SharpiteWindow>()).id,
        SP_CHROMIUM_INPUT,
        msg.as_ptr().cast(),
        null(),
    );
}

unsafe fn count_press(w: *mut SharpiteWindow, b: &GdkEventButton) {
    let (mut time, mut distance) = (0i32, 0i32);
    g_object_get(
        gtk_widget_get_settings((*w).surface).cast(),
        c"gtk-double-click-time".as_ptr(),
        &mut time as *mut i32,
        c"gtk-double-click-distance".as_ptr(),
        &mut distance as *mut i32,
        null::<c_char>(),
    );
    let w = &mut *w;
    let repeat = w.click_button == b.button
        && b.time.wrapping_sub(w.click_time) <= time as u32
        && (b.x - f64::from(w.click_x)).abs() <= f64::from(distance)
        && (b.y - f64::from(w.click_y)).abs() <= f64::from(distance);
    w.clicks = if repeat && w.clicks < 3 {
        w.clicks + 1
    } else {
        1
    };
    w.click_x = b.x as i32;
    w.click_y = b.y as i32;
    w.click_time = b.time;
    w.click_button = b.button;
}

unsafe extern "C" fn surface_input(
    widget: *mut GtkWidget,
    event: *mut GdkEvent,
    data: gpointer,
) -> gboolean {
    let w = data.cast::<SharpiteWindow>();
    let id = (*w).id;
    let (mut state, mut x, mut y) = (0, 0., 0.);
    gdk_event_get_state(event, &mut state);
    gdk_event_get_coords(event, &mut x, &mut y);
    let (x, y) = (x as i32, y as i32);
    let kind = (*event).type_;
    match kind {
        GDK_MOTION_NOTIFY | GDK_ENTER_NOTIFY | GDK_LEAVE_NOTIFY => {
            send(id, 1, x, y, state, (kind == GDK_LEAVE_NOTIFY) as i32, 0)
        }
        GDK_2BUTTON_PRESS | GDK_3BUTTON_PRESS => return 1,
        GDK_BUTTON_PRESS | GDK_BUTTON_RELEASE => {
            let b = (*event).button;
            if !(1..=3).contains(&b.button) {
                return 0;
            }
            let up = kind == GDK_BUTTON_RELEASE;
            if !up {
                gtk_widget_grab_focus(widget);
                if lookup(id) != w {
                    return 1;
                }
                count_press(w, &b);
            }
            send(
                id,
                if up { 3 } else { 2 },
                x,
                y,
                state,
                b.button as i32 - 1,
                (*w).clicks.max(1),
            );
        }
        GDK_SCROLL => {
            let (mut dx, mut dy) = (0., 0.);
            if gdk_event_get_scroll_deltas(event, &mut dx, &mut dy) == 0 {
                let d = (*event).scroll.direction;
                dx = ((d == GDK_SCROLL_RIGHT) as i32 - (d == GDK_SCROLL_LEFT) as i32).into();
                dy = ((d == GDK_SCROLL_DOWN) as i32 - (d == GDK_SCROLL_UP) as i32).into();
            }
            send(id, 4, x, y, state, (-120. * dx) as i32, (-120. * dy) as i32);
        }
        GDK_KEY_PRESS | GDK_KEY_RELEASE => {
            let down = kind == GDK_KEY_PRESS;
            let key = virtual_key((*event).key.keyval) as i32;
            send(
                id,
                if down { 5 } else { 6 },
                0,
                0,
                state,
                key,
                (*event).key.hardware_keycode.into(),
            );
            if lookup(id) == w
                && state & (GDK_CONTROL_MASK | GDK_MOD1_MASK | GDK_SUPER_MASK) == 0
                && gtk_im_context_filter_keypress((*w).input, &mut (*event).key) == 0
                && down
            {
                let c = if key == 13 {
                    13
                } else {
                    gdk_keyval_to_unicode((*event).key.keyval)
                };
                if c != 0 && (c == 13 || g_unichar_isprint(c) != 0) {
                    send(id, 7, 0, 0, state, c as i32, 0)
                }
            }
        }
        GDK_FOCUS_CHANGE => {
            let focus = (*event).focus_change.in_;
            if focus != 0 {
                gtk_im_context_set_client_window((*w).input, gtk_widget_get_window(widget));
                gtk_im_context_focus_in((*w).input);
            } else {
                gtk_im_context_focus_out((*w).input)
            }
            send(id, 8, 0, 0, 0, focus.into(), 0);
            return 0;
        }
        GDK_MAP | GDK_UNMAP => {
            send(id, 9, 0, 0, 0, (kind == GDK_MAP) as i32, 0);
            return 0;
        }
        _ => return 0,
    }
    1
}

pub(in crate::linux) unsafe fn enable_wayland_surface(w: *mut SharpiteWindow) {
    let surface = (*w).surface;
    (*w).input = gtk_im_multicontext_new();
    gtk_im_context_set_use_preedit((*w).input, 0);
    gtk_widget_set_can_focus(surface, 1);
    gtk_widget_add_events(
        surface,
        (GDK_POINTER_MOTION_MASK
            | GDK_BUTTON_PRESS_MASK
            | GDK_BUTTON_RELEASE_MASK
            | GDK_SCROLL_MASK
            | GDK_SMOOTH_SCROLL_MASK
            | GDK_ENTER_NOTIFY_MASK
            | GDK_LEAVE_NOTIFY_MASK
            | GDK_KEY_PRESS_MASK
            | GDK_KEY_RELEASE_MASK
            | GDK_FOCUS_CHANGE_MASK) as i32,
    );
    // GLib stores callbacks under a type-erased C function pointer.
    for (object, signal, callback) in [
        (
            (*w).input.cast::<GObject>(),
            c"commit",
            commit_text as *const (),
        ),
        (surface.cast(), c"draw", paint_surface as *const ()),
        (surface.cast(), c"event", surface_input as *const ()),
        (
            surface.cast(),
            c"notify::scale-factor",
            scale_changed as *const (),
        ),
    ] {
        g_signal_connect_data(
            object.cast(),
            signal.as_ptr(),
            Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                callback,
            )),
            w.cast(),
            None,
            0,
        );
    }
}
