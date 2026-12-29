//! Text clipboard services for the private GTK 4 UI host.
use crate::{abi::sp_reply_fn, gtk::*, host::has_ui_host};
use std::{
    cell::Cell,
    ffi::{c_char, c_void, CStr},
    ptr::{null, null_mut},
    rc::Rc,
};

pub(super) const READ_TIMEOUT_MS: u32 = 2000;

pub(super) unsafe fn clipboard() -> *mut GdkClipboard {
    if !has_ui_host() {
        return null_mut();
    }
    let display = gdk_display_get_default();
    if display.is_null() {
        return null_mut();
    }
    // A seatless compositor can display windows but cannot exchange selections.
    if gdk_display_get_default_seat(display).is_null() {
        return null_mut();
    }
    gdk_display_get_clipboard(display)
}

struct Read {
    main_loop: *mut GMainLoop,
    cancel: *mut GCancellable,
    timer: Cell<u32>,
    done: Cell<bool>,
    text: Cell<*mut c_char>,
}

impl Drop for Read {
    fn drop(&mut self) {
        unsafe {
            g_free(self.text.get().cast());
            g_object_unref(self.cancel.cast());
            g_main_loop_unref(self.main_loop);
        }
    }
}

unsafe extern "C" fn read_done(source: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let read = Rc::from_raw(data.cast::<Read>());
    let text = gdk_clipboard_read_text_finish(source.cast(), result, null_mut());
    if read.done.replace(true) {
        g_free(text.cast());
    } else {
        read.text.set(text);
        g_main_loop_quit(read.main_loop);
    }
}

unsafe extern "C" fn read_timeout(data: gpointer) -> gboolean {
    let read = &*data.cast::<Read>();
    read.timer.set(0);
    read.done.set(true);
    g_cancellable_cancel(read.cancel);
    g_main_loop_quit(read.main_loop);
    0
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_read(context: *mut c_void, reply: sp_reply_fn) {
    let Some(reply) = reply else { return };
    let clipboard = clipboard();
    if clipboard.is_null() {
        reply(context, 204, null(), null(), 0);
        return;
    }

    // The managed ABI borrows its callback token only for this call. The GDK
    // completion owns its separate native state and never sees the token.
    let read = Rc::new(Read {
        main_loop: g_main_loop_new(null_mut(), 0),
        cancel: g_cancellable_new(),
        timer: Cell::new(0),
        done: Cell::new(false),
        text: Cell::new(null_mut()),
    });
    read.timer.set(g_timeout_add(
        READ_TIMEOUT_MS,
        Some(read_timeout),
        Rc::as_ptr(&read).cast_mut().cast(),
    ));
    gdk_clipboard_read_text_async(
        clipboard,
        read.cancel,
        Some(read_done),
        Rc::into_raw(Rc::clone(&read)).cast_mut().cast(),
    );
    if !read.done.get() {
        g_main_loop_run(read.main_loop);
    }
    let timer = read.timer.replace(0);
    if timer != 0 {
        g_source_remove(timer);
    }
    let text = read.text.get();
    if text.is_null() {
        reply(context, 204, null(), null(), 0);
    } else if let Ok(length) = i32::try_from(CStr::from_ptr(text).to_bytes().len()) {
        reply(context, 200, c"text/plain".as_ptr(), text.cast(), length);
    } else {
        reply(context, 204, null(), null(), 0);
    }
}

unsafe fn text_provider(text: *const c_char) -> *mut GdkContentProvider {
    let string_type = g_type_from_name(c"gchararray".as_ptr());
    gdk_content_provider_new_typed(string_type, text)
}

unsafe fn bytes_provider(mime: &CStr, bytes: &[u8]) -> *mut GdkContentProvider {
    let data = g_bytes_new(bytes.as_ptr().cast(), bytes.len() as gsize);
    let provider = gdk_content_provider_new_for_bytes(mime.as_ptr(), data);
    g_bytes_unref(data);
    provider
}

unsafe extern "C" fn store_done(source: *mut GObject, result: *mut GAsyncResult, _: gpointer) {
    gdk_clipboard_store_finish(source.cast(), result, null_mut());
}

pub(super) unsafe fn write(clipboard: *mut GdkClipboard, provider: *mut GdkContentProvider) -> i32 {
    let assigned = gdk_clipboard_set_content(clipboard, provider);
    if !provider.is_null() {
        g_object_unref(provider.cast());
        if assigned != 0 {
            gdk_clipboard_store_async(clipboard, 0, null_mut(), Some(store_done), null_mut());
        }
    }
    assigned
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_write(text: *const c_char) -> i32 {
    let clipboard = clipboard();
    if clipboard.is_null() {
        return 0;
    }
    if text.is_null() {
        return write(clipboard, null_mut());
    }
    if CStr::from_ptr(text).to_str().is_err() {
        return 0;
    }
    write(clipboard, text_provider(text))
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_write_formats(
    text: *const c_char,
    html: *const c_char,
    sensitive: i32,
) -> i32 {
    let clipboard = clipboard();
    // GTK 4's MIME transfer path cannot reliably offer the slashless KDE
    // password-manager marker. Preserve the selection on a sensitive request.
    if clipboard.is_null() || text.is_null() || html.is_null() || sensitive != 0 {
        return 0;
    }
    if CStr::from_ptr(text).to_str().is_err() {
        return 0;
    }
    let Ok(html) = CStr::from_ptr(html).to_str() else {
        return 0;
    };
    let mut providers = [
        text_provider(text),
        bytes_provider(c"text/html", html.as_bytes()),
    ];
    // The union takes ownership of all constituent provider references.
    let provider = gdk_content_provider_new_union(providers.as_mut_ptr(), providers.len() as gsize);
    write(clipboard, provider)
}
