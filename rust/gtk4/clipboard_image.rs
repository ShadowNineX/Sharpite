//! PNG clipboard interchange for the private GTK 4 UI host.
use crate::{
    abi::{sp_clipboard_image_reply_fn, sp_clipboard_image_size, SP_CLIPBOARD_IMAGE_LIMIT},
    clipboard::{clipboard, write, READ_TIMEOUT_MS},
    gtk::*,
};
use std::{
    cell::{Cell, RefCell},
    ffi::{c_void, CStr},
    ptr::{null, null_mut},
    rc::Rc,
    slice,
};

const PNG: &CStr = c"image/png";
const HEADER_SIZE: usize = 24;
const ENCODED_LIMIT: usize = 2 * SP_CLIPBOARD_IMAGE_LIMIT as usize;
const CHUNK_SIZE: gsize = 64 * 1024;

struct Read {
    main_loop: *mut GMainLoop,
    cancel: *mut GCancellable,
    timer: Cell<u32>,
    done: Cell<bool>,
    succeeded: Cell<bool>,
    encoded: RefCell<Vec<u8>>,
}

impl Drop for Read {
    fn drop(&mut self) {
        unsafe {
            g_object_unref(self.cancel.cast());
            g_main_loop_unref(self.main_loop);
        }
    }
}

impl Read {
    fn append(&self, chunk: &[u8]) -> bool {
        let mut encoded = self.encoded.borrow_mut();
        if chunk.len() > ENCODED_LIMIT - encoded.len() || encoded.try_reserve(chunk.len()).is_err()
        {
            return false;
        }
        let check_header = encoded.len() < HEADER_SIZE;
        encoded.extend_from_slice(chunk);
        !check_header || encoded.len() < HEADER_SIZE || png_dimensions(&encoded).is_some()
    }

    fn finish(&self, succeeded: bool) {
        self.succeeded.set(succeeded);
        self.done.set(true);
        unsafe { g_main_loop_quit(self.main_loop) };
    }
}

unsafe extern "C" fn timed_out(data: gpointer) -> gboolean {
    let read = &*data.cast::<Read>();
    read.timer.set(0);
    read.finish(false);
    g_cancellable_cancel(read.cancel);
    0
}

unsafe fn read_chunk(stream: *mut GInputStream, read: Rc<Read>) {
    g_input_stream_read_bytes_async(
        stream,
        CHUNK_SIZE,
        0,
        read.cancel,
        Some(chunk_done),
        Rc::into_raw(read).cast_mut().cast(),
    );
}

unsafe extern "C" fn chunk_done(source: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let read = Rc::from_raw(data.cast::<Read>());
    let stream = source.cast::<GInputStream>();
    let bytes = g_input_stream_read_bytes_finish(stream, result, null_mut());
    if bytes.is_null() {
        if !read.done.get() {
            read.finish(false);
        }
        return;
    }
    let mut length = 0;
    let data = g_bytes_get_data(bytes, &mut length);
    let pending = !read.done.get();
    let accepted = pending
        && length > 0
        && !data.is_null()
        && read.append(slice::from_raw_parts(data.cast::<u8>(), length as usize));
    g_bytes_unref(bytes);
    if accepted {
        read_chunk(stream, read);
    } else if pending {
        read.finish(length == 0);
    }
}

unsafe extern "C" fn stream_ready(source: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let read = Rc::from_raw(data.cast::<Read>());
    let stream = gdk_clipboard_read_finish(source.cast(), result, null_mut(), null_mut());
    if stream.is_null() {
        if !read.done.get() {
            read.finish(false);
        }
        return;
    }
    if !read.done.get() {
        read_chunk(stream, read);
    }
    g_object_unref(stream.cast());
}

fn png_dimensions(encoded: &[u8]) -> Option<(i32, i32)> {
    let header = encoded.get(..HEADER_SIZE)?;
    if &header[..16] != b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR" {
        return None;
    }
    let width = i32::try_from(u32::from_be_bytes(header[16..20].try_into().ok()?)).ok()?;
    let height = i32::try_from(u32::from_be_bytes(header[20..24].try_into().ok()?)).ok()?;
    (sp_clipboard_image_size(width, height) != 0).then_some((width, height))
}

unsafe fn pixels(image: *mut GdkPixbuf, width: i32, height: i32) -> Option<Vec<u8>> {
    if image.is_null()
        || gdk_pixbuf_get_width(image) != width
        || gdk_pixbuf_get_height(image) != height
    {
        return None;
    }
    let length = sp_clipboard_image_size(width, height) as usize;
    let channels = gdk_pixbuf_get_n_channels(image) as usize;
    let stride = usize::try_from(gdk_pixbuf_get_rowstride(image)).ok()?;
    if !matches!(channels, 3 | 4) {
        return None;
    }
    let row_length = width as usize * channels;
    let last_byte = stride
        .checked_mul(height as usize - 1)?
        .checked_add(row_length)?;
    let data = gdk_pixbuf_read_pixels(image);
    if data.is_null()
        || stride < row_length
        || last_byte > gdk_pixbuf_get_byte_length(image) as usize
    {
        return None;
    }
    let mut rgba = Vec::new();
    rgba.try_reserve_exact(length).ok()?;
    let bytes = slice::from_raw_parts(data, last_byte);
    for row in bytes.chunks(stride) {
        if channels == 4 {
            rgba.extend_from_slice(&row[..row_length]);
        } else {
            for rgb in row[..row_length].chunks_exact(3) {
                rgba.extend_from_slice(rgb);
                rgba.push(255);
            }
        }
    }
    Some(rgba)
}

unsafe fn decode_png(encoded: &[u8]) -> Option<(i32, i32, Vec<u8>)> {
    let (width, height) = png_dimensions(encoded)?;
    let loader = gdk_pixbuf_loader_new_with_type(c"png".as_ptr(), null_mut());
    if loader.is_null() {
        return None;
    }
    let loaded =
        gdk_pixbuf_loader_write(loader, encoded.as_ptr(), encoded.len() as gsize, null_mut());
    let closed = gdk_pixbuf_loader_close(loader, null_mut());
    let image = if loaded != 0 && closed != 0 {
        pixels(gdk_pixbuf_loader_get_pixbuf(loader), width, height)
    } else {
        None
    };
    g_object_unref(loader.cast());
    image.map(|rgba| (width, height, rgba))
}

unsafe fn read_png(clipboard: *mut GdkClipboard) -> Option<(i32, i32, Vec<u8>)> {
    // The managed callback token lives only on the ABI caller's stack. GIO
    // owns this separate state, which can finish after cancellation.
    let read = Rc::new(Read {
        main_loop: g_main_loop_new(null_mut(), 0),
        cancel: g_cancellable_new(),
        timer: Cell::new(0),
        done: Cell::new(false),
        succeeded: Cell::new(false),
        encoded: RefCell::new(Vec::new()),
    });
    read.timer.set(g_timeout_add(
        READ_TIMEOUT_MS,
        Some(timed_out),
        Rc::as_ptr(&read).cast_mut().cast(),
    ));
    let mut formats = [PNG.as_ptr(), null()];
    gdk_clipboard_read_async(
        clipboard,
        formats.as_mut_ptr(),
        0,
        read.cancel,
        Some(stream_ready),
        Rc::into_raw(Rc::clone(&read)).cast_mut().cast(),
    );
    if !read.done.get() {
        g_main_loop_run(read.main_loop);
    }
    let timer = read.timer.replace(0);
    if timer != 0 {
        g_source_remove(timer);
    }
    // Release partial encoded bytes even when GIO still owns the cancelled state.
    let encoded = read.encoded.take();
    read.succeeded.get().then(|| decode_png(&encoded)).flatten()
}

unsafe fn image_formats(clipboard: *mut GdkClipboard) -> (bool, bool) {
    let mut count = 0;
    let formats =
        gdk_content_formats_get_mime_types(gdk_clipboard_get_formats(clipboard), &mut count);
    let mut image = false;
    for index in 0..count {
        let mime = CStr::from_ptr(*formats.add(index as usize));
        if mime == PNG {
            return (true, true);
        }
        image |= mime.to_bytes().starts_with(b"image/");
    }
    (false, image)
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_read_image(
    context: *mut c_void,
    reply: sp_clipboard_image_reply_fn,
) {
    let Some(reply) = reply else { return };
    let clipboard = clipboard();
    if clipboard.is_null() {
        reply(context, -1, 0, 0, null(), 0);
        return;
    }
    let (png, image) = image_formats(clipboard);
    if png {
        if let Some((width, height, rgba)) = read_png(clipboard) {
            reply(context, 1, width, height, rgba.as_ptr(), rgba.len() as i32);
            return;
        }
    }
    reply(context, if image { -1 } else { 0 }, 0, 0, null(), 0);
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
    let clipboard = clipboard();
    if clipboard.is_null() {
        return 0;
    }
    let rgba = g_bytes_new(data.cast(), length as gsize);
    let image = gdk_pixbuf_new_from_bytes(rgba, GDK_COLORSPACE_RGB, 1, 8, width, height, width * 4);
    g_bytes_unref(rgba);
    if image.is_null() {
        return 0;
    }
    let mut encoded = null_mut();
    let mut size = 0;
    let saved = gdk_pixbuf_save_to_bufferv(
        image,
        &mut encoded,
        &mut size,
        c"png".as_ptr(),
        null_mut(),
        null_mut(),
        null_mut(),
    );
    g_object_unref(image.cast());
    if saved == 0 || encoded.is_null() || size == 0 || size as usize > ENCODED_LIMIT {
        g_free(encoded.cast());
        return 0;
    }
    let png = g_bytes_new_take(encoded.cast(), size);
    let provider = gdk_content_provider_new_for_bytes(PNG.as_ptr(), png);
    g_bytes_unref(png);
    if provider.is_null() {
        return 0;
    }
    write(clipboard, provider)
}
