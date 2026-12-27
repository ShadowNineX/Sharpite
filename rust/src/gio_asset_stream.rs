//! GIO response body stream shared by the GTK 3 and GTK 4 WebKit adapters.
use crate::{abi::sp_asset_stream, gtk::*};
use std::{
    ffi::{c_char, c_void},
    ptr::null_mut,
};

#[repr(C)]
struct AssetStream {
    parent: GInputStream,
    source: sp_asset_stream,
    position: i64,
}
static mut STREAM_TYPE: GType = 0;
static mut STREAM_PARENT: *mut GObjectClass = null_mut();

unsafe fn release_asset(stream: *mut AssetStream) {
    if !(*stream).source.ctx.is_null() {
        if let Some(close) = (*stream).source.close {
            close((*stream).source.ctx);
        }
        (*stream).source.ctx = null_mut();
    }
}
unsafe extern "C" fn cancel_asset(_: *mut GCancellable, data: gpointer) {
    let source = &*(data as *const sp_asset_stream);
    if let Some(cancel) = source.cancel {
        cancel(source.ctx);
    }
}
unsafe extern "C" fn read_asset(
    input: *mut GInputStream,
    bytes: *mut c_void,
    length: gsize,
    cancel: *mut GCancellable,
    error: *mut *mut GError,
) -> gssize {
    let stream = input as *mut AssetStream;
    if !cancel.is_null() && g_cancellable_set_error_if_cancelled(cancel, error) != 0 {
        return -1;
    }
    let connection = if !cancel.is_null() && (*stream).source.cancel.is_some() {
        g_cancellable_connect(
            cancel,
            Some(std::mem::transmute::<
                unsafe extern "C" fn(*mut GCancellable, gpointer),
                unsafe extern "C" fn(),
            >(cancel_asset)),
            (&mut (*stream).source as *mut sp_asset_stream).cast(),
            None,
        )
    } else {
        0
    };
    let count = match (*stream).source.read {
        Some(read) => read(
            (*stream).source.ctx,
            (*stream).position,
            bytes,
            length.min(65536) as i32,
        ),
        None => -1,
    };
    if connection != 0 {
        g_cancellable_disconnect(cancel, connection);
    }
    if !cancel.is_null() && g_cancellable_set_error_if_cancelled(cancel, error) != 0 {
        return -1;
    }
    if count < 0 {
        g_set_error_literal(
            error,
            g_io_error_quark(),
            G_IO_ERROR_FAILED as i32,
            b"Could not read the app resource\0".as_ptr().cast(),
        );
        return -1;
    }
    (*stream).position += count as i64;
    count as gssize
}
unsafe extern "C" fn close_asset(
    input: *mut GInputStream,
    _: *mut GCancellable,
    _: *mut *mut GError,
) -> gboolean {
    release_asset(input.cast());
    1
}
unsafe extern "C" fn finalize_asset(object: *mut GObject) {
    release_asset(object.cast());
    if let Some(finalize) = (*STREAM_PARENT).finalize {
        finalize(object);
    }
}
unsafe extern "C" fn stream_class_init(class: gpointer, _: gpointer) {
    let class = class as *mut GInputStreamClass;
    STREAM_PARENT = g_type_class_peek_parent(class.cast()).cast();
    (*class).read_fn = Some(read_asset);
    (*class).close_fn = Some(close_asset);
    (*class).parent_class.finalize = Some(finalize_asset);
}
unsafe fn stream_type() -> GType {
    if STREAM_TYPE == 0 {
        STREAM_TYPE = g_type_register_static_simple(
            g_input_stream_get_type(),
            b"SharpiteAssetStreamRust\0".as_ptr().cast(),
            std::mem::size_of::<GInputStreamClass>() as u32,
            Some(stream_class_init),
            std::mem::size_of::<AssetStream>() as u32,
            None,
            0,
        );
    }
    STREAM_TYPE
}

/// Copies the native ABI descriptor and transfers its context to this GInputStream.
/// The caller owns the returned reference.
pub(crate) unsafe fn new_stream(source: sp_asset_stream) -> *mut GInputStream {
    let asset = g_object_new(stream_type(), std::ptr::null::<c_char>()) as *mut AssetStream;
    (*asset).source = source;
    asset.cast()
}
