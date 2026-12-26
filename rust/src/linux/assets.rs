use super::*;
use std::ffi::{c_char, c_void};
use std::ptr::{null, null_mut};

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

unsafe fn binary_download(request: *mut WebKitURISchemeRequest) -> bool {
    g_str_has_prefix(
        webkit_uri_scheme_request_get_uri(request),
        b"sharpite://localhost/_sharpite/binary/\0".as_ptr().cast(),
    ) != 0
}
unsafe fn binary_upload(request: *mut WebKitURISchemeRequest) -> bool {
    g_str_has_prefix(
        webkit_uri_scheme_request_get_uri(request),
        b"sharpite://localhost/_sharpite/upload/\0".as_ptr().cast(),
    ) != 0
}

unsafe extern "C" fn response(
    ctx: *mut c_void,
    status: i32,
    mime: *const c_char,
    extra: *const c_char,
    bytes: *const c_void,
    length: i32,
    body: *const sp_asset_stream,
) {
    let request = ctx as *mut WebKitURISchemeRequest;
    if (extra.is_null() && status != 200) || length < 0 || (bytes.is_null() && length != 0) {
        if !body.is_null() {
            if let Some(close) = (*body).close {
                close((*body).ctx);
            }
        }
        let error = g_error_new_literal(
            g_quark_from_static_string(b"sharpite\0".as_ptr().cast()),
            status,
            b"Asset unavailable\0".as_ptr().cast(),
        );
        webkit_uri_scheme_request_finish_error(request, error);
        g_error_free(error);
        return;
    }
    let stream = if body.is_null() {
        let copy = g_memdup2(bytes, length as gsize);
        g_memory_input_stream_new_from_data(copy, length as gssize, Some(g_free))
    } else {
        let asset = g_object_new(stream_type(), null::<c_char>()) as *mut AssetStream;
        (*asset).source = *body;
        asset.cast()
    };
    let reply = webkit_uri_scheme_response_new(
        stream,
        if body.is_null() {
            length as i64
        } else {
            (*body).length
        },
    );
    let mime = if mime.is_null() {
        b"application/octet-stream\0".as_ptr().cast()
    } else {
        mime
    };
    webkit_uri_scheme_response_set_content_type(reply, mime);
    let headers = soup_message_headers_new(SOUP_MESSAGE_HEADERS_RESPONSE);
    if !extra.is_null() {
        webkit_uri_scheme_response_set_status(
            reply,
            status as u32,
            soup_status_get_phrase(status as u32),
        );
        soup_message_headers_append(headers, b"Content-Type\0".as_ptr().cast(), mime);
        let lines = g_strsplit(extra, b"\r\n\0".as_ptr().cast(), -1);
        let mut line = lines;
        while !(*line).is_null() {
            let colon = libc::strchr(*line, b':' as i32);
            if !colon.is_null() {
                *colon = 0;
                soup_message_headers_append(headers, *line, g_strchug(g_strchomp(colon.add(1))));
            }
            line = line.add(1);
        }
        g_strfreev(lines);
    } else if binary_download(request) || binary_upload(request) {
        webkit_uri_scheme_response_set_status(reply, status as u32, b"OK\0".as_ptr().cast());
        soup_message_headers_append(headers, b"Content-Type\0".as_ptr().cast(), mime);
        soup_message_headers_append(
            headers,
            b"Cache-Control\0".as_ptr().cast(),
            b"no-store\0".as_ptr().cast(),
        );
        soup_message_headers_append(
            headers,
            b"X-Content-Type-Options\0".as_ptr().cast(),
            b"nosniff\0".as_ptr().cast(),
        );
    }
    if extra.is_null() {
        soup_message_headers_append(
            headers,
            b"Content-Security-Policy\0".as_ptr().cast(),
            b"frame-src 'none'; child-src 'none'; object-src 'none'; frame-ancestors 'none'\0"
                .as_ptr()
                .cast(),
        );
    }
    webkit_uri_scheme_response_set_http_headers(reply, headers);
    webkit_uri_scheme_request_finish_with_response(request, reply);
    g_object_unref(reply.cast());
    g_object_unref(stream.cast());
}

#[no_mangle]
pub unsafe extern "C" fn sp_asset_middleware(
    request: sp_asset_request_fn,
    _: sp_asset_cancel_fn,
    middleware: i32,
    names: *const c_char,
) {
    ASSET_REQUEST = request;
    ASSET_MIDDLEWARE = (middleware != 0) as gboolean;
    g_strfreev(RESOURCE_SCHEMES);
    RESOURCE_SCHEMES = g_strsplit(names, b"\n\0".as_ptr().cast(), -1);
    let mut name = RESOURCE_SCHEMES;
    while !(*name).is_null() {
        let scheme = g_strconcat(
            b"sharpite-res-\0".as_ptr().cast::<c_char>(),
            *name,
            null::<c_char>(),
        );
        g_free((*name).cast());
        *name = scheme;
        name = name.add(1);
    }
    register_resource_schemes(webkit_web_context_get_default());
}

#[no_mangle]
pub unsafe extern "C" fn sp_asset_complete(
    id: i32,
    ticket: i32,
    status: i32,
    mime: *const c_char,
    headers: *const c_char,
    body: *const c_void,
    length: i32,
    stream: *const sp_asset_stream,
) {
    let window = lookup(id);
    let mut request: gpointer = null_mut();
    if window.is_null()
        || (*window).asset_requests.is_null()
        || g_hash_table_steal_extended(
            (*window).asset_requests,
            ticket as isize as *const c_void,
            null_mut(),
            &mut request,
        ) == 0
    {
        if !stream.is_null() {
            if let Some(close) = (*stream).close {
                close((*stream).ctx);
            }
        }
        return;
    }
    response(request, status, mime, headers, body, length, stream);
    g_object_unref(request);
}

unsafe extern "C" fn read_upload(ctx: *mut c_void, bytes: *mut c_void, length: i32) -> i32 {
    let Some(get_body) = REQUEST_BODY else {
        return 0;
    };
    let stream = get_body(ctx.cast());
    if stream.is_null() {
        return (length == 0) as i32;
    }
    let mut count = 0;
    let mut extra: u8 = 0;
    let accepted = (length == 0
        || (g_input_stream_read_all(
            stream,
            bytes,
            length as gsize,
            &mut count,
            null_mut(),
            null_mut(),
        ) != 0
            && count == length as gsize))
        && g_input_stream_read(
            stream,
            (&mut extra as *mut u8).cast(),
            1,
            null_mut(),
            null_mut(),
        ) == 0;
    g_object_unref(stream.cast());
    accepted as i32
}

unsafe fn begin_asset_request(window: *mut SharpiteWindow, request: *mut WebKitURISchemeRequest) {
    let headers = g_string_new(null());
    let body = g_byte_array_new();
    let http = webkit_uri_scheme_request_get_http_headers(request);
    let mut valid = true;
    if !http.is_null() {
        let mut iterator: SoupMessageHeadersIter = std::mem::zeroed();
        let (mut name, mut value) = (null(), null());
        soup_message_headers_iter_init(&mut iterator, http);
        while soup_message_headers_iter_next(&mut iterator, &mut name, &mut value) != 0 {
            if (*headers).len + libc::strlen(name) as gsize + libc::strlen(value) as gsize + 2
                > SP_ASSET_HEADER_LIMIT as gsize
            {
                valid = false;
                break;
            }
            g_string_append_printf(headers, b"%s:%s\n\0".as_ptr().cast(), name, value);
        }
    }
    let stream = if valid {
        REQUEST_BODY.map_or(null_mut(), |f| f(request))
    } else {
        null_mut()
    };
    if !stream.is_null() {
        let mut bytes = [0u8; 16384];
        loop {
            let count = g_input_stream_read(
                stream,
                bytes.as_mut_ptr().cast(),
                bytes.len() as gsize,
                null_mut(),
                null_mut(),
            );
            if count <= 0 {
                valid = count == 0;
                break;
            }
            if (*body).len as usize + count as usize > SP_ASSET_REQUEST_BODY_LIMIT as usize {
                valid = false;
                break;
            }
            g_byte_array_append(body, bytes.as_ptr(), count as u32);
        }
        g_object_unref(stream.cast());
    }
    if valid {
        if (*window).asset_requests.is_null() {
            (*window).asset_requests = g_hash_table_new_full(
                Some(g_direct_hash),
                Some(g_direct_equal),
                None,
                Some(g_object_unref),
            );
        }
        NEXT_ASSET_TICKET = NEXT_ASSET_TICKET.wrapping_add(1);
        let ticket = NEXT_ASSET_TICKET;
        g_hash_table_insert(
            (*window).asset_requests,
            ticket as isize as gpointer,
            g_object_ref(request.cast()),
        );
        if let Some(callback) = ASSET_REQUEST {
            callback(
                (*window).id,
                ticket,
                webkit_uri_scheme_request_get_uri(request),
                webkit_uri_scheme_request_get_http_method(request),
                (*headers).str_,
                (*body).data.cast(),
                (*body).len as i32,
            );
        }
    } else {
        response(
            request.cast(),
            413,
            b"text/plain\0".as_ptr().cast(),
            b"Content-Length: 0\r\n\0".as_ptr().cast(),
            null(),
            0,
            null(),
        );
    }
    g_byte_array_unref(body);
    g_string_free(headers, 1);
}

unsafe extern "C" fn scheme(request: *mut WebKitURISchemeRequest, data: gpointer) {
    let view = webkit_uri_scheme_request_get_web_view(request);
    let window =
        g_object_get_data(view.cast(), b"sharpite-window\0".as_ptr().cast()) as *mut SharpiteWindow;
    let uri = webkit_uri_scheme_request_get_uri(request);
    if !data.is_null() {
        if !window.is_null() && matches!(ASSET_REQUEST, Some(_)) {
            begin_asset_request(window, request);
        } else {
            response(
                request.cast(),
                404,
                b"text/plain\0".as_ptr().cast(),
                b"Content-Length: 0\r\n\0".as_ptr().cast(),
                null(),
                0,
                null(),
            );
        }
    } else if g_str_has_prefix(uri, b"sharpite-asset://\0".as_ptr().cast()) != 0 {
        if !window.is_null() && matches!(ASSETS, Some(_)) {
            let headers = webkit_uri_scheme_request_get_http_headers(request);
            let range = if headers.is_null() {
                null()
            } else {
                soup_message_headers_get_list(headers, b"Range\0".as_ptr().cast())
            };
            let origin = if headers.is_null() {
                null()
            } else {
                soup_message_headers_get_one(headers, b"Origin\0".as_ptr().cast())
            };
            ASSETS.unwrap()(
                (*window).id,
                uri,
                webkit_uri_scheme_request_get_http_method(request),
                range,
                origin,
                request.cast(),
                Some(response),
            );
        } else {
            response(request.cast(), 404, null(), null(), null(), 0, null());
        }
    } else if binary_upload(request) {
        let accepted = !window.is_null()
            && matches!(UPLOADS, Some(_))
            && matches!(REQUEST_BODY, Some(_))
            && g_strcmp0(
                webkit_uri_scheme_request_get_http_method(request),
                b"POST\0".as_ptr().cast(),
            ) == 0
            && UPLOADS.unwrap()((*window).id, uri, request.cast(), Some(read_upload)) != 0;
        response(
            request.cast(),
            if accepted { 200 } else { 404 },
            b"text/plain\0".as_ptr().cast(),
            null(),
            null(),
            0,
            null(),
        );
    } else if !window.is_null()
        && matches!(ASSET_REQUEST, Some(_))
        && ASSET_MIDDLEWARE != 0
        && !binary_download(request)
    {
        begin_asset_request(window, request);
    } else if !window.is_null()
        && matches!(ASSETS, Some(_))
        && (!binary_download(request)
            || g_strcmp0(
                webkit_uri_scheme_request_get_http_method(request),
                b"GET\0".as_ptr().cast(),
            ) == 0)
    {
        ASSETS.unwrap()(
            (*window).id,
            uri,
            null(),
            null(),
            null(),
            request.cast(),
            Some(response),
        );
    } else {
        response(request.cast(), 404, null(), null(), null(), 0, null());
    }
}

pub(super) unsafe fn register_resource_schemes(context: *mut WebKitWebContext) {
    if RESOURCE_SCHEMES.is_null() || (*RESOURCE_SCHEMES).is_null() {
        return;
    }
    let key = b"sharpite-resource-schemes\0".as_ptr().cast();
    let mut registered = g_object_get_data(context.cast(), key) as *mut GHashTable;
    if registered.is_null() {
        registered = g_hash_table_new_full(Some(g_str_hash), Some(g_str_equal), Some(g_free), None);
        g_object_set_data_full(
            context.cast(),
            key,
            registered.cast(),
            Some(std::mem::transmute::<
                unsafe extern "C" fn(*mut GHashTable),
                unsafe extern "C" fn(gpointer),
            >(g_hash_table_unref)),
        );
    }
    let security = webkit_web_context_get_security_manager(context);
    let mut name = RESOURCE_SCHEMES;
    while !(*name).is_null() {
        if g_hash_table_contains(registered, (*name).cast()) == 0 {
            g_hash_table_add(registered, g_strdup(*name).cast());
            webkit_web_context_register_uri_scheme(
                context,
                *name,
                Some(scheme),
                1usize as gpointer,
                None,
            );
            webkit_security_manager_register_uri_scheme_as_cors_enabled(security, *name);
            webkit_security_manager_register_uri_scheme_as_secure(security, *name);
        }
        name = name.add(1);
    }
}

pub(super) unsafe fn register_assets(context: *mut WebKitWebContext) {
    let security = webkit_web_context_get_security_manager(context);
    for name in [b"sharpite\0".as_slice(), b"sharpite-asset\0".as_slice()] {
        webkit_web_context_register_uri_scheme(
            context,
            name.as_ptr().cast(),
            Some(scheme),
            null_mut(),
            None,
        );
        webkit_security_manager_register_uri_scheme_as_cors_enabled(security, name.as_ptr().cast());
    }
    webkit_security_manager_register_uri_scheme_as_secure(
        security,
        b"sharpite-asset\0".as_ptr().cast(),
    );
    register_resource_schemes(context);
}
