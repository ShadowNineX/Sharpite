//! Bounded local resources for the private GTK 4 host.
use crate::{abi::sp_asset_stream, gtk::*, host::asset_owner, webkit_asset_response::response};
use std::{
    cell::{Cell, RefCell},
    ffi::{c_char, c_void, CStr, CString},
    ptr::null,
};

const PREFIX: &[u8] = b"sharpite://localhost/";

/// Check the exact local origin and exclude private transport paths. The
/// caller still passes the original URI and query to the host asset store.
pub(super) fn allowed(uri: &CStr) -> bool {
    let bytes = uri.to_bytes();
    let Some(tail) = bytes.strip_prefix(PREFIX) else {
        return false;
    };
    let path_len = tail
        .iter()
        .position(|byte| matches!(byte, b'?' | b'#'))
        .unwrap_or(tail.len());
    unsafe {
        let start = uri.as_ptr().add(PREFIX.len());
        let decoded = g_uri_unescape_segment(start, start.add(path_len), null());
        if decoded.is_null() {
            return false;
        }
        let path = CStr::from_ptr(decoded).to_bytes();
        let key = path.strip_suffix(b"/").unwrap_or(path);
        let allowed = !path.starts_with(b"/")
            && !key.contains(&b'\\')
            && !key.contains(&b':')
            && (key.is_empty()
                || (key.split(|byte| *byte == b'/').next() != Some(b"_sharpite")
                    && key
                        .split(|byte| *byte == b'/')
                        .all(|segment| !matches!(segment, b"" | b"." | b".."))));
        g_free(decoded.cast());
        allowed
    }
}

pub(super) unsafe fn register(context: *mut WebKitWebContext) {
    let security = webkit_web_context_get_security_manager(context);
    webkit_security_manager_register_uri_scheme_as_cors_enabled(security, c"sharpite".as_ptr());
    webkit_web_context_register_uri_scheme(
        context,
        c"sharpite".as_ptr(),
        Some(serve),
        std::ptr::null_mut(),
        None,
    );
}

struct Reply {
    request: *mut WebKitURISchemeRequest,
    sent: Cell<bool>,
    streams: RefCell<Vec<*mut c_void>>,
}

type ActiveReply = (usize, *const Reply);

thread_local! {
    static NEXT_REPLY: Cell<usize> = const { Cell::new(1) };
    static ACTIVE_REPLY: Cell<Option<ActiveReply>> = const { Cell::new(None) };
}

impl Reply {
    fn begin(&self) -> Option<(usize, Option<ActiveReply>)> {
        let token = NEXT_REPLY.with(|next| {
            let token = next.get();
            if token == 0 {
                return None;
            }
            next.set(token.checked_add(1).unwrap_or(0));
            Some(token)
        })?;
        let previous = ACTIVE_REPLY.replace(Some((token, self)));
        Some((token, previous))
    }

    fn first_use_of_stream(&self, context: *mut c_void) -> bool {
        // A stream context can transfer ownership at most once per token.
        let mut streams = self.streams.borrow_mut();
        if streams.contains(&context) {
            return false;
        }
        streams.push(context);
        true
    }
}

unsafe extern "C" fn serve(request: *mut WebKitURISchemeRequest, _: gpointer) {
    let uri = webkit_uri_scheme_request_get_uri(request);
    let method = webkit_uri_scheme_request_get_http_method(request);
    let view = webkit_uri_scheme_request_get_web_view(request);
    if let Some((id, Some(callback))) = asset_owner(view) {
        if !uri.is_null()
            && !method.is_null()
            && CStr::from_ptr(method) == c"GET"
            && allowed(CStr::from_ptr(uri))
        {
            let reply = Reply {
                request,
                sent: Cell::new(false),
                streams: RefCell::new(Vec::new()),
            };
            if let Some((token, previous)) = reply.begin() {
                // Like GTK3, this callback replies inline. Unlike asynchronous
                // middleware, it lends a token only until the callback returns.
                callback(
                    id,
                    uri,
                    null(),
                    null(),
                    null(),
                    token as gpointer,
                    Some(send),
                );
                ACTIVE_REPLY.set(previous);
                if reply.sent.get() {
                    return;
                }
            }
        }
    }
    response(
        request.cast(),
        404,
        c"text/plain".as_ptr(),
        null(),
        null(),
        0,
        null(),
    );
}

unsafe extern "C" fn send(
    context: *mut c_void,
    status: i32,
    mime: *const c_char,
    headers: *const c_char,
    bytes: *const c_void,
    length: i32,
    stream: *const sp_asset_stream,
) {
    let Some((token, reply)) = ACTIVE_REPLY.get() else {
        return;
    };
    // Out-of-scope calls cannot access a native request or transfer a stream.
    if token != context as usize {
        return;
    }
    let reply = &*reply;
    if !stream.is_null() && !reply.first_use_of_stream((*stream).ctx) {
        return;
    }
    if reply.sent.replace(true) {
        if let Some(stream) = stream.as_ref() {
            if let Some(close) = stream.close {
                close(stream.ctx);
            }
        }
        return;
    }
    // Responses can depend on the receiving window. Limit reuse across views,
    // and keep an app-supplied policy as an additional independent restriction.
    let mut scoped_headers = b"Cache-Control: no-store\r\nContent-Security-Policy: default-src 'self'; frame-src 'none'; child-src 'none'; object-src 'none'; frame-ancestors 'none'\r\n".to_vec();
    if !headers.is_null() {
        scoped_headers.extend_from_slice(CStr::from_ptr(headers).to_bytes());
    }
    let scoped_headers =
        CString::new(scoped_headers).expect("C header fields contain no interior NUL");
    response(
        reply.request.cast(),
        status,
        mime,
        scoped_headers.as_ptr(),
        bytes,
        length,
        stream,
    );
}
