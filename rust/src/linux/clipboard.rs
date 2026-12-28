use super::*;
use std::ffi::{c_char, c_void};
use std::ptr::{null, null_mut};

unsafe fn clipboard() -> *mut GtkClipboard {
    let display = gdk_display_get_default();
    // GTK's Wayland clipboard requires a seat, even when a window can render without one.
    if display.is_null() || gdk_display_get_default_seat(display).is_null() {
        return null_mut();
    }
    gtk_clipboard_get_for_display(
        display,
        gdk_atom_intern_static_string(b"CLIPBOARD\0".as_ptr().cast()),
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_read(ctx: *mut c_void, reply: sp_reply_fn) {
    let Some(reply) = reply else { return };
    let c = clipboard();
    if c.is_null() {
        reply(ctx, 204, null(), null(), 0);
        return;
    }
    let text = gtk_clipboard_wait_for_text(c);
    if text.is_null() {
        reply(ctx, 204, null(), null(), 0);
    } else {
        reply(
            ctx,
            200,
            b"text/plain\0".as_ptr().cast(),
            text.cast(),
            libc::strlen(text) as i32,
        );
        g_free(text.cast());
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_write(text: *const c_char) -> i32 {
    let c = clipboard();
    if c.is_null() {
        return 0;
    }
    gtk_clipboard_set_text(
        c,
        if text.is_null() {
            b"\0".as_ptr().cast()
        } else {
            text
        },
        -1,
    );
    if text.is_null() {
        gtk_clipboard_clear(c);
    } else {
        gtk_clipboard_store(c);
    }
    1
}

#[repr(C)]
struct Formats {
    text: *mut c_char,
    html: *mut c_char,
}

unsafe extern "C" fn get_format(
    _: *mut GtkClipboard,
    selection: *mut GtkSelectionData,
    format: u32,
    data: gpointer,
) {
    let contents = &*(data as *const Formats);
    if format == 0 {
        gtk_selection_data_set_text(selection, contents.text, -1);
    } else {
        let value = if format == 1 {
            contents.html as *const c_char
        } else {
            b"secret\0".as_ptr().cast()
        };
        gtk_selection_data_set(
            selection,
            gtk_selection_data_get_target(selection),
            8,
            value.cast(),
            libc::strlen(value) as i32,
        );
    }
}

unsafe extern "C" fn free_formats(_: *mut GtkClipboard, data: gpointer) {
    let contents = Box::from_raw(data as *mut Formats);
    g_free(contents.text.cast());
    g_free(contents.html.cast());
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_write_formats(
    text: *const c_char,
    html: *const c_char,
    sensitive: i32,
) -> i32 {
    let c = clipboard();
    if c.is_null() || text.is_null() || (html.is_null() && sensitive == 0) {
        return 0;
    }
    let list = gtk_target_list_new(null(), 0);
    gtk_target_list_add_text_targets(list, 0);
    if !html.is_null() {
        gtk_target_list_add(
            list,
            gdk_atom_intern_static_string(b"text/html\0".as_ptr().cast()),
            0,
            1,
        );
    }
    if sensitive != 0 {
        gtk_target_list_add(
            list,
            gdk_atom_intern_static_string(b"x-kde-passwordManagerHint\0".as_ptr().cast()),
            0,
            2,
        );
    }
    let mut count = 0;
    let targets = gtk_target_table_new_from_list(list, &mut count);
    gtk_target_list_unref(list);
    let contents = Box::into_raw(Box::new(Formats {
        text: g_strdup(text),
        html: g_strdup(html),
    }));
    let assigned = gtk_clipboard_set_with_data(
        c,
        targets,
        count as u32,
        Some(get_format),
        Some(free_formats),
        contents.cast(),
    );
    gtk_target_table_free(targets, count);
    if assigned == 0 {
        free_formats(c, contents.cast());
        return 0;
    }
    if sensitive == 0 {
        gtk_clipboard_set_can_store(c, null(), 0);
        gtk_clipboard_store(c);
    }
    1
}

unsafe extern "C" fn image_prepared(
    loader: *mut GdkPixbufLoader,
    width: i32,
    height: i32,
    data: gpointer,
) {
    if sp_clipboard_image_size(width, height) == 0 {
        *(data as *mut gboolean) = 0;
        gdk_pixbuf_loader_set_size(loader, 1, 1);
    }
}

unsafe fn decode_image(
    c: *mut GtkClipboard,
    target: GdkAtom,
    mime: *const c_char,
) -> *mut GdkPixbuf {
    let selection = gtk_clipboard_wait_for_contents(c, target);
    if selection.is_null() {
        return null_mut();
    }
    let mut image = null_mut();
    let length = gtk_selection_data_get_length(selection);
    if length > 0 && length <= 2 * (64 * 1024 * 1024 - 8) {
        let loader = gdk_pixbuf_loader_new_with_mime_type(mime, null_mut());
        if !loader.is_null() {
            let mut valid: gboolean = 1;
            g_signal_connect_data(
                loader.cast(),
                b"size-prepared\0".as_ptr().cast(),
                Some(std::mem::transmute::<
                    unsafe extern "C" fn(*mut GdkPixbufLoader, i32, i32, gpointer),
                    unsafe extern "C" fn(),
                >(image_prepared)),
                (&mut valid as *mut gboolean).cast(),
                None,
                0,
            );
            let data = gtk_selection_data_get_data(selection);
            let mut offset = 0;
            while !data.is_null() && valid != 0 && offset < length {
                let chunk = (length - offset).min(65536);
                valid = (gdk_pixbuf_loader_write(
                    loader,
                    data.add(offset as usize),
                    chunk as gsize,
                    null_mut(),
                ) != 0
                    && valid != 0) as gboolean;
                offset += chunk;
            }
            if gdk_pixbuf_loader_close(loader, null_mut()) != 0 && !data.is_null() && valid != 0 {
                let pixbuf = gdk_pixbuf_loader_get_pixbuf(loader);
                if !pixbuf.is_null() {
                    image = g_object_ref(pixbuf.cast()).cast();
                }
            }
            g_object_unref(loader.cast());
        }
    }
    gtk_selection_data_free(selection);
    image
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_read_image(
    ctx: *mut c_void,
    reply: sp_clipboard_image_reply_fn,
) {
    let Some(reply) = reply else { return };
    let c = clipboard();
    if c.is_null() {
        reply(ctx, -1, 0, 0, null(), 0);
        return;
    }
    let formats: [&[u8]; 8] = [
        b"image/png\0",
        b"image/tiff\0",
        b"image/jpeg\0",
        b"image/bmp\0",
        b"image/x-bmp\0",
        b"image/x-MS-bmp\0",
        b"image/gif\0",
        b"image/webp\0",
    ];
    let mut targets: *mut GdkAtom = null_mut();
    let mut count = 0;
    let mut status = 0;
    let mut image = null_mut();
    if gtk_clipboard_wait_for_targets(c, &mut targets, &mut count) != 0 {
        for format in formats {
            let target = gdk_atom_intern(format.as_ptr().cast(), 0);
            if (0..count).any(|i| *targets.add(i as usize) == target) {
                status = -1;
                image = decode_image(c, target, format.as_ptr().cast());
                if !image.is_null() {
                    break;
                }
            }
        }
    }
    g_free(targets.cast());
    if image.is_null() {
        reply(ctx, status, 0, 0, null(), 0);
        return;
    }
    let width = gdk_pixbuf_get_width(image);
    let height = gdk_pixbuf_get_height(image);
    let length = sp_clipboard_image_size(width, height);
    let channels = gdk_pixbuf_get_n_channels(image);
    let stride = gdk_pixbuf_get_rowstride(image);
    let pixels = gdk_pixbuf_read_pixels(image);
    if length == 0
        || pixels.is_null()
        || gdk_pixbuf_get_bits_per_sample(image) != 8
        || gdk_pixbuf_get_colorspace(image) != GDK_COLORSPACE_RGB
        || channels
            != if gdk_pixbuf_get_has_alpha(image) != 0 {
                4
            } else {
                3
            }
        || stride < width * channels
        || (stride as u64) * ((height - 1) as u64) + (width * channels) as u64
            > gdk_pixbuf_get_byte_length(image) as u64
    {
        reply(ctx, -1, 0, 0, null(), 0);
    } else if channels == 4 && stride == width * 4 {
        reply(ctx, 1, width, height, pixels, length);
    } else {
        let rgba = g_try_malloc(length as gsize) as *mut u8;
        if rgba.is_null() {
            reply(ctx, -1, 0, 0, null(), 0);
        } else {
            for y in 0..height {
                let src = pixels.add(y as usize * stride as usize);
                let dst = rgba.add(y as usize * width as usize * 4);
                if channels == 4 {
                    std::ptr::copy_nonoverlapping(src, dst, (width * 4) as usize);
                } else {
                    for x in 0..width as usize {
                        std::ptr::copy_nonoverlapping(src.add(x * 3), dst.add(x * 4), 3);
                        *dst.add(x * 4 + 3) = 255;
                    }
                }
            }
            reply(ctx, 1, width, height, rgba, length);
            g_free(rgba.cast());
        }
    }
    g_object_unref(image.cast());
}

unsafe extern "C" fn get_image(
    _: *mut GtkClipboard,
    selection: *mut GtkSelectionData,
    _: u32,
    data: gpointer,
) {
    gtk_selection_data_set_pixbuf(selection, data.cast());
}
unsafe extern "C" fn free_image(_: *mut GtkClipboard, data: gpointer) {
    g_object_unref(data);
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_write_image(
    width: i32,
    height: i32,
    data: *const u8,
    length: i32,
) -> i32 {
    if data.is_null() || length <= 0 || sp_clipboard_image_size(width, height) != length {
        return 0;
    }
    let c = clipboard();
    if c.is_null() {
        return 0;
    }
    let image = gdk_pixbuf_new(GDK_COLORSPACE_RGB, 1, 8, width, height);
    if image.is_null() {
        return 0;
    }
    let pixels = gdk_pixbuf_get_pixels(image);
    let stride = gdk_pixbuf_get_rowstride(image);
    for y in 0..height {
        std::ptr::copy_nonoverlapping(
            data.add(y as usize * width as usize * 4),
            pixels.add(y as usize * stride as usize),
            (width * 4) as usize,
        );
    }
    let list = gtk_target_list_new(null(), 0);
    gtk_target_list_add_image_targets(list, 0, 1);
    let mut count = 0;
    let targets = gtk_target_table_new_from_list(list, &mut count);
    gtk_target_list_unref(list);
    let assigned = count > 0
        && gtk_clipboard_set_with_data(
            c,
            targets,
            count as u32,
            Some(get_image),
            Some(free_image),
            image.cast(),
        ) != 0;
    gtk_target_table_free(targets, count);
    if !assigned {
        g_object_unref(image.cast());
        return 0;
    }
    gtk_clipboard_set_can_store(c, null(), 0);
    gtk_clipboard_store(c);
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    type TextReply = (i32, bool, i32);
    type ImageReply = (i32, i32, i32, bool, i32);

    unsafe extern "C" fn receive_text(
        context: *mut c_void,
        status: i32,
        mime: *const c_char,
        data: *const c_void,
        length: i32,
    ) {
        *context.cast::<Option<TextReply>>() =
            Some((status, mime.is_null() && data.is_null(), length));
    }

    unsafe extern "C" fn receive_image(
        context: *mut c_void,
        status: i32,
        width: i32,
        height: i32,
        data: *const u8,
        length: i32,
    ) {
        *context.cast::<Option<ImageReply>>() =
            Some((status, width, height, data.is_null(), length));
    }

    #[test]
    #[ignore = "requires a private Wayland compositor with no input seat"]
    fn seatless_wayland_clipboard_reports_unavailable_without_aborting() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        unsafe {
            assert_ne!(gtk_init_check(null_mut(), null_mut()), 0);
            let display = gdk_display_get_default();
            assert!(!display.is_null());
            assert_ne!(
                g_type_check_instance_is_a(display.cast(), gdk_wayland_display_get_type()),
                0,
                "expected a native Wayland display"
            );
            assert!(
                gdk_display_get_default_seat(display).is_null(),
                "the private compositor must have no input seat"
            );

            let mut text_reply: Option<TextReply> = None;
            sp_clipboard_read(
                std::ptr::from_mut(&mut text_reply).cast(),
                Some(receive_text),
            );
            assert_eq!(text_reply, Some((204, true, 0)));
            let mut image_reply: Option<ImageReply> = None;
            sp_clipboard_read_image(
                std::ptr::from_mut(&mut image_reply).cast(),
                Some(receive_image),
            );
            assert_eq!(image_reply, Some((-1, 0, 0, true, 0)));

            let text = c"Private clipboard fixture";
            let markup = c"<b>Private clipboard fixture</b>";
            let pixel = [255, 0, 0, 128];
            assert_eq!(sp_clipboard_write(text.as_ptr()), 0);
            assert_eq!(sp_clipboard_write(null()), 0);
            assert_eq!(
                sp_clipboard_write_formats(text.as_ptr(), markup.as_ptr(), 0),
                0
            );
            assert_eq!(sp_clipboard_write_formats(text.as_ptr(), null(), 1), 0);
            assert_eq!(sp_clipboard_write_image(1, 1, pixel.as_ptr(), 4), 0);
            println!("PASS: seatless Wayland clipboard rejects writes and reports empty or unavailable reads");
        }
    }
}
