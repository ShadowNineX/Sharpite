//! WebKitGTK URI responses shared by GTK 3 and GTK 4.
use crate::{abi::sp_asset_stream, gtk::*};
use std::ffi::{c_char, c_void, CStr};

#[path = "gio_asset_stream.rs"]
mod gio_asset_stream;

pub(super) unsafe fn binary_download(request: *mut WebKitURISchemeRequest) -> bool {
    g_str_has_prefix(
        webkit_uri_scheme_request_get_uri(request),
        b"sharpite://localhost/_sharpite/binary/\0".as_ptr().cast(),
    ) != 0
}
pub(super) unsafe fn binary_upload(request: *mut WebKitURISchemeRequest) -> bool {
    g_str_has_prefix(
        webkit_uri_scheme_request_get_uri(request),
        b"sharpite://localhost/_sharpite/upload/\0".as_ptr().cast(),
    ) != 0
}

pub(crate) unsafe extern "C" fn response(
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
        gio_asset_stream::new_stream(*body)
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
            if let Some(index) = CStr::from_ptr(*line)
                .to_bytes()
                .iter()
                .position(|&b| b == b':')
            {
                let colon = (*line).add(index);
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
