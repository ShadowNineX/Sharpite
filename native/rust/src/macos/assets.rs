//! Request-body readers used by the WebKit URL-scheme handler.
//!
//! The request is borrowed only for the synchronous managed callback. WebKit
//! may supply either NSData or an NSInputStream; the latter must be checked for
//! both short and overlong bodies before accepting an upload.
use crate::abi::*;
use dispatch2::{DispatchQoS, DispatchQueue, GlobalQueueIdentifier};
use objc2::{class, msg_send, runtime::AnyObject};
use objc2_foundation::NSString;
use std::cell::RefCell;
use std::collections::{HashMap, HashSet};
use std::ffi::{c_char, c_void, CStr};
use std::ptr;
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Arc,
};

#[link(name = "objc")]
extern "C" {
    fn objc_retain(object: *mut AnyObject) -> *mut AnyObject;
    fn objc_release(object: *mut AnyObject);
}

struct Task {
    object: *mut AnyObject,
    token: u64,
    ticket: Option<i32>,
    pump: Option<Arc<Stream>>,
}
impl Drop for Task {
    fn drop(&mut self) {
        unsafe { objc_release(self.object) }
    }
}

// The ABI explicitly permits cancel concurrent with read and requires close
// after the final read. Arc retains the source until the worker has returned.
struct Stream {
    source: sp_asset_stream,
    cancelled: AtomicBool,
}
unsafe impl Send for Stream {}
unsafe impl Sync for Stream {}
impl Stream {
    fn cancel(&self) {
        if !self.cancelled.swap(true, Ordering::AcqRel) {
            if let Some(cancel) = self.source.cancel {
                unsafe { cancel(self.source.ctx) }
            }
        }
    }
}
impl Drop for Stream {
    fn drop(&mut self) {
        if let Some(close) = self.source.close {
            unsafe { close(self.source.ctx) }
        }
    }
}

#[derive(Default)]
struct State {
    assets: sp_asset_fn,
    uploads: sp_upload_fn,
    request: sp_asset_request_fn,
    cancel: sp_asset_cancel_fn,
    middleware: bool,
    schemes: Vec<String>,
    next_ticket: i32,
    next_token: u64,
    tasks: HashMap<(i32, usize), Task>,
    tickets: HashMap<(i32, i32), (usize, u64)>,
    closing: HashSet<i32>,
    shutting_down: bool,
}
thread_local! { static STATE: RefCell<State> = RefCell::new(State::default()); }

/// Installs the borrowed managed callbacks before creating any webviews.
pub(super) fn configure_callbacks(assets: sp_asset_fn, uploads: sp_upload_fn) {
    STATE.with(|state| {
        let mut state = state.borrow_mut();
        state.shutting_down = false;
        state.assets = assets;
        state.uploads = uploads;
    });
}

#[no_mangle]
pub extern "C" fn sp_supports_upload() -> i32 {
    1
}

/// Called once when the UI host creates a window, before starting scheme tasks.
pub(super) fn open_window(id: i32) {
    STATE.with(|state| {
        state.borrow_mut().closing.remove(&id);
    });
}

/// Registers the standard and configured resource schemes on a fresh WebKit configuration.
pub(super) unsafe fn register_schemes(configuration: *mut AnyObject, handler: *mut AnyObject) {
    if configuration.is_null() || handler.is_null() {
        return;
    }
    let schemes = STATE.with(|state| state.borrow().schemes.clone());
    for scheme in ["sharpite", "sharpite-asset"]
        .into_iter()
        .chain(schemes.iter().map(String::as_str))
    {
        let name = NSString::from_str(scheme);
        let _: () = msg_send![configuration, setURLSchemeHandler: handler, forURLScheme: &*name];
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_asset_middleware(
    request: sp_asset_request_fn,
    cancel: sp_asset_cancel_fn,
    middleware: i32,
    names: *const c_char,
) {
    let names = if names.is_null() {
        ""
    } else {
        CStr::from_ptr(names).to_str().unwrap_or("")
    };
    STATE.with(|state| {
        let mut state = state.borrow_mut();
        state.request = request;
        state.cancel = cancel;
        state.middleware = middleware != 0;
        state.schemes = names
            .split('\n')
            .filter(|name| !name.is_empty())
            .map(|name| format!("sharpite-res-{name}"))
            .collect();
    });
}

fn alive(id: i32, task: usize, token: u64) -> bool {
    STATE.with(|state| {
        state
            .borrow()
            .tasks
            .get(&(id, task))
            .is_some_and(|entry| entry.token == token)
    })
}

fn remove(id: i32, task: usize, token: u64, cancel: bool) {
    let removed = STATE.with(|state| {
        let mut state = state.borrow_mut();
        if !state
            .tasks
            .get(&(id, task))
            .is_some_and(|entry| entry.token == token)
        {
            return None;
        }
        let entry = state.tasks.remove(&(id, task)).unwrap();
        if let Some(ticket) = entry.ticket {
            state.tickets.remove(&(id, ticket));
        }
        Some((entry, state.cancel))
    });
    if let Some((entry, callback)) = removed {
        if cancel {
            if let Some(pump) = &entry.pump {
                pump.cancel();
            }
            if let (Some(ticket), Some(callback)) = (entry.ticket, callback) {
                unsafe { callback(id, ticket) }
            }
        }
    }
}

/// Called for WebKit's stopURLSchemeTask callback, on the UI thread.
pub(super) unsafe fn stop(id: i32, task: *mut AnyObject) {
    let token = STATE.with(|state| {
        state
            .borrow()
            .tasks
            .get(&(id, task as usize))
            .map(|entry| entry.token)
    });
    if let Some(token) = token {
        remove(id, task as usize, token, true);
    }
}

/// Cancels outstanding tasks before a window or its handler is released.
pub(super) unsafe fn close_window(id: i32) {
    STATE.with(|state| {
        state.borrow_mut().closing.insert(id);
    });
    let tasks = STATE.with(|state| {
        state
            .borrow()
            .tasks
            .iter()
            .filter(|((window, _), _)| *window == id)
            .map(|((_, task), entry)| (*task, entry.token))
            .collect::<Vec<_>>()
    });
    for (task, token) in tasks {
        remove(id, task, token, true);
    }
}

/// Cancels all tasks and drops the managed callback pointers.
pub(super) unsafe fn shutdown() {
    STATE.with(|state| {
        state.borrow_mut().shutting_down = true;
    });
    let ids = STATE.with(|state| {
        state
            .borrow()
            .tasks
            .keys()
            .map(|(id, _)| *id)
            .collect::<Vec<_>>()
    });
    for id in ids {
        close_window(id);
    }
    STATE.with(|state| {
        let mut state = state.borrow_mut();
        let next_ticket = state.next_ticket;
        let next_token = state.next_token;
        let closing = std::mem::take(&mut state.closing);
        *state = State {
            next_ticket,
            next_token,
            closing,
            shutting_down: true,
            ..State::default()
        };
    });
}

struct Held(*mut AnyObject);
impl Drop for Held {
    fn drop(&mut self) {
        unsafe { objc_release(self.0) }
    }
}
unsafe fn hold_task(id: i32, task: usize, token: u64) -> Option<Held> {
    STATE.with(|state| {
        state
            .borrow()
            .tasks
            .get(&(id, task))
            .filter(|entry| entry.token == token)
            .map(|entry| Held(objc_retain(entry.object)))
    })
}
unsafe fn utf8(object: *mut AnyObject) -> *const c_char {
    if object.is_null() {
        ptr::null()
    } else {
        msg_send![object, UTF8String]
    }
}
unsafe fn text(object: *mut AnyObject) -> String {
    let bytes = utf8(object);
    if bytes.is_null() {
        String::new()
    } else {
        CStr::from_ptr(bytes).to_string_lossy().into_owned()
    }
}
unsafe fn string(bytes: *const c_char) -> objc2::rc::Retained<NSString> {
    NSString::from_str(if bytes.is_null() {
        ""
    } else {
        CStr::from_ptr(bytes).to_str().unwrap_or("")
    })
}
unsafe fn fail(id: i32, task: usize, token: u64, domain: &str, code: isize) {
    let Some(held) = hold_task(id, task, token) else {
        return;
    };
    let domain = NSString::from_str(domain);
    let error: *mut AnyObject = msg_send![class!(NSError), errorWithDomain: &*domain, code: code, userInfo: ptr::null::<AnyObject>()];
    remove(id, task, token, false);
    let _: () = msg_send![held.0, didFailWithError: error];
}

#[repr(C)]
struct Reply {
    id: i32,
    task: usize,
    token: u64,
}

unsafe extern "C" fn reply_asset(
    context: *mut c_void,
    status: i32,
    mime: *const c_char,
    headers: *const c_char,
    bytes: *const c_void,
    length: i32,
    stream: *const sp_asset_stream,
) {
    let reply = &*(context.cast::<Reply>());
    let source = if stream.is_null() {
        None
    } else {
        Some(Arc::new(Stream {
            source: *stream,
            cancelled: AtomicBool::new(false),
        }))
    };
    if !alive(reply.id, reply.task, reply.token) {
        return;
    }
    if (headers.is_null() && status != 200)
        || length < 0
        || (bytes.is_null() && length != 0)
        || source.as_ref().is_some_and(|s| {
            s.source.read.is_none() || s.source.close.is_none() || s.source.length < -1
        })
    {
        fail(
            reply.id,
            reply.task,
            reply.token,
            "Sharpite",
            status as isize,
        );
        return;
    }
    let Some(held) = hold_task(reply.id, reply.task, reply.token) else {
        return;
    };
    let request: *mut AnyObject = msg_send![held.0, request];
    let url: *mut AnyObject = msg_send![request, URL];
    let mime = string(mime);
    let response: *mut AnyObject = if headers.is_null() {
        let response: *mut AnyObject = msg_send![class!(NSURLResponse), alloc];
        msg_send![response, initWithURL: url, MIMEType: &*mime, expectedContentLength: length as isize,
            textEncodingName: ptr::null::<AnyObject>()]
    } else {
        let fields: *mut AnyObject = msg_send![class!(NSMutableDictionary), dictionary];
        let content_type = NSString::from_str("Content-Type");
        let _: () = msg_send![fields, setObject: &*mime, forKey: &*content_type];
        let raw = CStr::from_ptr(headers).to_string_lossy();
        for line in raw.split("\r\n") {
            if let Some((name, value)) = line.split_once(": ") {
                let key = NSString::from_str(name);
                let previous: *mut AnyObject = msg_send![fields, objectForKey: &*key];
                let combined = if previous.is_null() {
                    value.to_owned()
                } else {
                    format!("{}, {}", text(previous), value)
                };
                let value = NSString::from_str(&combined);
                let _: () = msg_send![fields, setObject: &*value, forKey: &*key];
            }
        }
        let version = NSString::from_str("HTTP/1.1");
        let response: *mut AnyObject = msg_send![class!(NSHTTPURLResponse), alloc];
        msg_send![response, initWithURL: url, statusCode: status as isize, HTTPVersion: &*version, headerFields: fields]
    };
    if response.is_null() {
        fail(
            reply.id,
            reply.task,
            reply.token,
            "Sharpite",
            status as isize,
        );
        return;
    }
    let response = Held(response);
    if let Some(source) = source {
        STATE.with(|state| {
            if let Some(entry) = state.borrow_mut().tasks.get_mut(&(reply.id, reply.task)) {
                if entry.token == reply.token {
                    entry.pump = Some(source.clone());
                }
            }
        });
        let _: () = msg_send![held.0, didReceiveResponse: response.0];
        if alive(reply.id, reply.task, reply.token) {
            pump(reply.id, reply.task, reply.token, source, 0);
        }
    } else {
        let _: () = msg_send![held.0, didReceiveResponse: response.0];
        if !alive(reply.id, reply.task, reply.token) {
            return;
        }
        if length > 0 {
            let data: *mut AnyObject =
                msg_send![class!(NSData), dataWithBytes: bytes, length: length as usize];
            let _: () = msg_send![held.0, didReceiveData: data];
        }
        if alive(reply.id, reply.task, reply.token) {
            remove(reply.id, reply.task, reply.token, false);
            let _: () = msg_send![held.0, didFinish];
        }
    }
}

fn pump(id: i32, task: usize, token: u64, source: Arc<Stream>, offset: i64) {
    let requested = if source.source.length < 0 {
        65536
    } else {
        (source.source.length - offset).clamp(0, 65536) as usize
    };
    DispatchQueue::global_queue(GlobalQueueIdentifier::QualityOfService(DispatchQoS::UserInitiated)).exec_async(move || {
        let mut bytes = vec![0u8; requested];
        let count = unsafe { source.source.read.unwrap()(source.source.ctx, offset, bytes.as_mut_ptr().cast(), requested as i32) };
        DispatchQueue::main().exec_async(move || unsafe {
            if !alive(id, task, token) { return; }
            if count < 0 || count as usize > requested || (count == 0 && source.source.length >= 0 && offset != source.source.length) {
                fail(id, task, token, "NSURLErrorDomain", -1016);
                return;
            }
            let Some(held) = hold_task(id, task, token) else { return; };
            if count > 0 {
                let data: *mut AnyObject = msg_send![class!(NSData), dataWithBytes: bytes.as_ptr(), length: count as usize];
                let _: () = msg_send![held.0, didReceiveData: data];
            }
            if !alive(id, task, token) { return; }
            let Some(next) = offset.checked_add(count as i64) else {
                fail(id, task, token, "NSURLErrorDomain", -1016);
                return;
            };
            if count == 0 || next == source.source.length {
                remove(id, task, token, false);
                let _: () = msg_send![held.0, didFinish];
            } else { pump(id, task, token, source, next); }
        });
    });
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
    let target = STATE.with(|state| {
        let mut state = state.borrow_mut();
        let target = state.tickets.remove(&(id, ticket));
        if let Some((task, token)) = target {
            if let Some(entry) = state.tasks.get_mut(&(id, task)) {
                if entry.token == token {
                    entry.ticket = None;
                }
            }
        }
        target
    });
    if let Some((task, token)) = target {
        let mut reply = Reply { id, task, token };
        reply_asset(
            (&mut reply as *mut Reply).cast(),
            status,
            mime,
            headers,
            body,
            length,
            stream,
        );
    } else if !stream.is_null() {
        if let Some(close) = (*stream).close {
            close((*stream).ctx);
        }
    }
}

unsafe fn begin_request(
    id: i32,
    task: usize,
    token: u64,
    request: *mut AnyObject,
    callback: unsafe extern "C" fn(
        i32,
        i32,
        *const c_char,
        *const c_char,
        *const c_char,
        *const c_void,
        i32,
    ),
) {
    let fields: *mut AnyObject = msg_send![request, allHTTPHeaderFields];
    let mut headers = String::new();
    if !fields.is_null() {
        let keys: *mut AnyObject = msg_send![fields, allKeys];
        let count: usize = msg_send![keys, count];
        for index in 0..count {
            let key: *mut AnyObject = msg_send![keys, objectAtIndex: index];
            let value: *mut AnyObject = msg_send![fields, objectForKey: key];
            headers.push_str(&text(key));
            headers.push(':');
            headers.push_str(&text(value));
            headers.push('\n');
            if headers.len() > SP_ASSET_HEADER_LIMIT as usize {
                break;
            }
        }
    }
    let body = if headers.len() <= SP_ASSET_HEADER_LIMIT as usize {
        request_body(request)
    } else {
        None
    };
    let Some(body) = body else {
        let mut reply = Reply { id, task, token };
        reply_asset(
            (&mut reply as *mut Reply).cast(),
            413,
            c"text/plain".as_ptr(),
            c"Content-Length: 0\r\n".as_ptr(),
            ptr::null(),
            0,
            ptr::null(),
        );
        return;
    };
    let ticket = STATE.with(|state| {
        let mut state = state.borrow_mut();
        if !state
            .tasks
            .get(&(id, task))
            .is_some_and(|entry| entry.token == token)
        {
            return None;
        }
        // Never reuse a ticket in this process: a late managed completion may
        // arrive after a window has closed or the host has restarted.
        let ticket = state.next_ticket.checked_add(1)?;
        state.next_ticket = ticket;
        state.tickets.insert((id, ticket), (task, token));
        state.tasks.get_mut(&(id, task)).unwrap().ticket = Some(ticket);
        Some(ticket)
    });
    let Some(ticket) = ticket else {
        fail(id, task, token, "Sharpite", 500);
        return;
    };
    let url: *mut AnyObject = msg_send![request, URL];
    let absolute: *mut AnyObject = msg_send![url, absoluteString];
    let method: *mut AnyObject = msg_send![request, HTTPMethod];
    // HTTP header fields cannot contain NUL; truncate defensively if a malformed
    // platform value somehow contains one, matching UTF8String's C ABI behavior.
    let headers = std::ffi::CString::new(headers.split('\0').next().unwrap_or("")).unwrap();
    callback(
        id,
        ticket,
        utf8(absolute),
        utf8(method),
        headers.as_ptr(),
        body.as_ptr().cast(),
        body.len() as i32,
    );
}

/// Called for WebKit's startURLSchemeTask callback, on the UI thread.
pub(super) unsafe fn start(id: i32, task: *mut AnyObject) {
    if id <= 0 || task.is_null() {
        return;
    }
    let address = task as usize;
    let token = STATE.with(|state| {
        let mut state = state.borrow_mut();
        if state.shutting_down
            || state.closing.contains(&id)
            || state.tasks.contains_key(&(id, address))
        {
            return None;
        }
        let token = state.next_token.checked_add(1)?;
        state.next_token = token;
        state.tasks.insert(
            (id, address),
            Task {
                object: objc_retain(task),
                token,
                ticket: None,
                pump: None,
            },
        );
        Some(token)
    });
    let Some(token) = token else {
        return;
    };
    let Some(held) = hold_task(id, address, token) else {
        return;
    };
    let request: *mut AnyObject = msg_send![held.0, request];
    if request.is_null() {
        fail(id, address, token, "Sharpite", 404);
        return;
    }
    let url: *mut AnyObject = msg_send![request, URL];
    if url.is_null() {
        fail(id, address, token, "Sharpite", 404);
        return;
    }
    let absolute: *mut AnyObject = msg_send![url, absoluteString];
    let scheme: *mut AnyObject = msg_send![url, scheme];
    let host: *mut AnyObject = msg_send![url, host];
    let method: *mut AnyObject = msg_send![request, HTTPMethod];
    let url_text = text(absolute);
    let scheme = text(scheme).to_ascii_lowercase();
    let local = scheme == "sharpite" && text(host).eq_ignore_ascii_case("localhost");
    let (assets, uploads, request_callback, middleware, resource) = STATE.with(|state| {
        let state = state.borrow();
        (
            state.assets,
            state.uploads,
            state.request,
            state.middleware,
            state.schemes.contains(&scheme),
        )
    });
    let mut reply = Reply {
        id,
        task: address,
        token,
    };
    let context = (&mut reply as *mut Reply).cast();
    if url_text.starts_with("sharpite://localhost/_sharpite/upload/") {
        let accepted = text(method) == "POST"
            && uploads.is_some_and(|upload| {
                upload(id, utf8(absolute), request.cast(), Some(read_upload)) != 0
            });
        reply_asset(
            context,
            if accepted { 200 } else { 404 },
            c"text/plain".as_ptr(),
            c"Content-Length: 0\r\n".as_ptr(),
            ptr::null(),
            0,
            ptr::null(),
        );
    } else if scheme == "sharpite-asset" && assets.is_some() {
        let range_name = NSString::from_str("Range");
        let origin_name = NSString::from_str("Origin");
        let range: *mut AnyObject = msg_send![request, valueForHTTPHeaderField: &*range_name];
        let origin: *mut AnyObject = msg_send![request, valueForHTTPHeaderField: &*origin_name];
        assets.unwrap()(
            id,
            utf8(absolute),
            utf8(method),
            utf8(range),
            utf8(origin),
            context,
            Some(reply_asset),
        );
    } else if request_callback.is_some() && ((middleware && local) || resource) {
        begin_request(id, address, token, request, request_callback.unwrap());
    } else if local && assets.is_some() {
        assets.unwrap()(
            id,
            utf8(absolute),
            ptr::null(),
            ptr::null(),
            ptr::null(),
            context,
            Some(reply_asset),
        );
    } else {
        reply_asset(
            context,
            404,
            ptr::null(),
            ptr::null(),
            ptr::null(),
            0,
            ptr::null(),
        );
    }
}

/// Copies a request body for middleware, rejecting errors and oversized data.
/// The returned buffer is owned by Rust and remains valid for the synchronous
/// managed request callback.
pub(super) unsafe fn request_body(request: *mut AnyObject) -> Option<Vec<u8>> {
    if request.is_null() {
        return None;
    }
    let data: *mut AnyObject = msg_send![request, HTTPBody];
    if !data.is_null() {
        let length: usize = msg_send![data, length];
        if length > SP_ASSET_REQUEST_BODY_LIMIT as usize {
            return None;
        }
        if length == 0 {
            return Some(Vec::new());
        }
        let bytes: *const u8 = msg_send![data, bytes];
        if bytes.is_null() {
            return None;
        }
        return Some(std::slice::from_raw_parts(bytes, length).to_vec());
    }
    let stream: *mut AnyObject = msg_send![request, HTTPBodyStream];
    if stream.is_null() {
        return Some(Vec::new());
    }
    let _: () = msg_send![stream, open];
    let mut result = Vec::new();
    let mut buffer = [0u8; 16384];
    let valid = loop {
        let count: isize = msg_send![stream, read: buffer.as_mut_ptr(), maxLength: buffer.len()];
        if count == 0 {
            break true;
        }
        if count < 0
            || count as usize > buffer.len()
            || result.len() + count as usize > SP_ASSET_REQUEST_BODY_LIMIT as usize
        {
            break false;
        }
        result.extend_from_slice(&buffer[..count as usize]);
    };
    let _: () = msg_send![stream, close];
    valid.then_some(result)
}

/// Called only after the managed host has validated and consumed an upload
/// ticket. `context` is the borrowed NSURLRequest for that synchronous call.
pub(super) unsafe extern "C" fn read_upload(
    context: *mut c_void,
    bytes: *mut c_void,
    length: i32,
) -> i32 {
    if context.is_null()
        || !(0..=SP_ASSET_REQUEST_BODY_LIMIT).contains(&length)
        || (length != 0 && bytes.is_null())
    {
        return 0;
    }
    let request = context.cast::<AnyObject>();
    let data: *mut AnyObject = msg_send![request, HTTPBody];
    if !data.is_null() {
        let actual: usize = msg_send![data, length];
        if actual != length as usize {
            return 0;
        }
        if length != 0 {
            let source: *const u8 = msg_send![data, bytes];
            if source.is_null() {
                return 0;
            }
            ptr::copy_nonoverlapping(source, bytes.cast::<u8>(), actual);
        }
        return 1;
    }
    let stream: *mut AnyObject = msg_send![request, HTTPBodyStream];
    if stream.is_null() {
        return i32::from(length == 0);
    }
    let _: () = msg_send![stream, open];
    let mut remaining = length as usize;
    let mut destination = bytes.cast::<u8>();
    let mut valid = true;
    while remaining > 0 {
        let count: isize = msg_send![stream, read: destination, maxLength: remaining];
        if count <= 0 || count as usize > remaining {
            valid = false;
            break;
        }
        remaining -= count as usize;
        destination = destination.add(count as usize);
    }
    if valid {
        let mut extra = 0u8;
        let count: isize = msg_send![stream, read: &mut extra, maxLength: 1usize];
        valid = count == 0;
    }
    let _: () = msg_send![stream, close];
    i32::from(valid)
}

#[cfg(test)]
mod tests {
    use super::*;
    use objc2::{
        runtime::{AnyClass, ClassBuilder, Sel},
        sel,
    };
    use std::cell::Cell;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use std::sync::OnceLock;

    thread_local! {
        static TEST_REQUEST: Cell<*mut AnyObject> = const { Cell::new(ptr::null_mut()) };
        static TEST_RESPONSE: Cell<usize> = const { Cell::new(0) };
        static TEST_FINISHED: Cell<usize> = const { Cell::new(0) };
        static TEST_UPLOAD_OK: Cell<bool> = const { Cell::new(false) };
    }
    unsafe extern "C-unwind" fn test_request(_: &AnyObject, _: Sel) -> *mut AnyObject {
        TEST_REQUEST.with(Cell::get)
    }
    unsafe extern "C-unwind" fn test_response(_: &AnyObject, _: Sel, _: *mut AnyObject) {
        TEST_RESPONSE.with(|value| value.set(value.get() + 1));
    }
    unsafe extern "C-unwind" fn test_finish(_: &AnyObject, _: Sel) {
        TEST_FINISHED.with(|value| value.set(value.get() + 1));
    }
    fn task_class() -> &'static AnyClass {
        static CLASS: OnceLock<&'static AnyClass> = OnceLock::new();
        CLASS.get_or_init(|| {
            let mut builder =
                ClassBuilder::new(c"SharpiteRustAssetTestTask", class!(NSObject)).unwrap();
            unsafe {
                builder.add_method(
                    sel!(request),
                    test_request as unsafe extern "C-unwind" fn(_, _) -> _,
                );
                builder.add_method(
                    sel!(didReceiveResponse:),
                    test_response as unsafe extern "C-unwind" fn(_, _, _),
                );
                builder.add_method(
                    sel!(didFinish),
                    test_finish as unsafe extern "C-unwind" fn(_, _),
                );
            }
            builder.register()
        })
    }

    unsafe extern "C" fn test_upload(
        _: i32,
        _: *const c_char,
        request: *mut c_void,
        read: sp_read_body_fn,
    ) -> i32 {
        let mut bytes = [0u8; 3];
        let Some(read) = read else {
            return 0;
        };
        let valid = read(request, bytes.as_mut_ptr().cast(), 2) == 0
            && read(request, bytes.as_mut_ptr().cast(), 3) == 1
            && &bytes == b"abc";
        TEST_UPLOAD_OK.with(|value| value.set(valid));
        i32::from(valid)
    }

    #[derive(Default)]
    struct Counts {
        cancelled: AtomicUsize,
        closed: AtomicUsize,
    }

    unsafe extern "C" fn cancel(context: *mut c_void) {
        (*(context as *const Counts))
            .cancelled
            .fetch_add(1, Ordering::SeqCst);
    }
    unsafe extern "C" fn close(context: *mut c_void) {
        (*(context as *const Counts))
            .closed
            .fetch_add(1, Ordering::SeqCst);
    }
    fn source(counts: &Counts) -> sp_asset_stream {
        sp_asset_stream {
            ctx: (counts as *const Counts).cast_mut().cast(),
            length: -1,
            read: None,
            close: Some(close),
            cancel: Some(cancel),
        }
    }

    #[test]
    fn invalid_upload_arguments_are_rejected_before_accessing_request() {
        unsafe {
            let request = ptr::dangling_mut::<c_void>();
            let mut byte = 0u8;
            assert_eq!(
                0,
                read_upload(ptr::null_mut(), (&mut byte as *mut u8).cast(), 1)
            );
            assert_eq!(0, read_upload(request, (&mut byte as *mut u8).cast(), -1));
            assert_eq!(0, read_upload(request, ptr::null_mut(), 1));
            assert_eq!(
                0,
                read_upload(
                    request,
                    (&mut byte as *mut u8).cast(),
                    SP_ASSET_REQUEST_BODY_LIMIT + 1
                )
            );
        }
    }

    #[test]
    fn cancelled_stream_closes_once_only_after_outstanding_reader_releases_it() {
        let counts = Counts::default();
        let stream = Arc::new(Stream {
            source: source(&counts),
            cancelled: AtomicBool::new(false),
        });
        let reader = stream.clone();
        stream.cancel();
        stream.cancel();
        drop(stream);
        assert_eq!(1, counts.cancelled.load(Ordering::SeqCst));
        assert_eq!(0, counts.closed.load(Ordering::SeqCst));
        drop(reader);
        assert_eq!(1, counts.closed.load(Ordering::SeqCst));
    }

    #[test]
    fn late_reply_closes_stream_without_invoking_cancel() {
        let counts = Counts::default();
        let stream = source(&counts);
        unsafe {
            sp_asset_complete(
                198321,
                76255,
                200,
                ptr::null(),
                ptr::null(),
                ptr::null(),
                0,
                &stream,
            );
        }
        assert_eq!(1, counts.closed.load(Ordering::SeqCst));
        assert_eq!(0, counts.cancelled.load(Ordering::SeqCst));
    }

    static CANCELLED_TICKET: AtomicUsize = AtomicUsize::new(0);
    static CANCEL_CALLBACKS: AtomicUsize = AtomicUsize::new(0);
    unsafe extern "C" fn cancel_ticket(_: i32, ticket: i32) {
        CANCELLED_TICKET.store(ticket as usize, Ordering::SeqCst);
        CANCEL_CALLBACKS.fetch_add(1, Ordering::SeqCst);
    }

    #[test]
    fn stopping_pending_request_cancels_once_and_late_reply_is_ignored() {
        unsafe {
            let id = 193827;
            let task: *mut AnyObject = msg_send![class!(NSObject), new];
            let address = task as usize;
            STATE.with(|state| {
                let mut state = state.borrow_mut();
                state.cancel = Some(cancel_ticket);
                state.tasks.insert(
                    (id, address),
                    Task {
                        object: task,
                        token: 42,
                        ticket: Some(51),
                        pump: None,
                    },
                );
                state.tickets.insert((id, 51), (address, 42));
            });
            stop(id, task);
            stop(id, task);
            assert_eq!(51, CANCELLED_TICKET.load(Ordering::SeqCst));
            assert_eq!(1, CANCEL_CALLBACKS.load(Ordering::SeqCst));
            let counts = Counts::default();
            let stream = source(&counts);
            sp_asset_complete(
                id,
                51,
                200,
                ptr::null(),
                ptr::null(),
                ptr::null(),
                0,
                &stream,
            );
            assert_eq!(1, counts.closed.load(Ordering::SeqCst));
            assert!(!alive(id, address, 42));
            STATE.with(|state| state.borrow_mut().cancel = None);
        }
    }

    #[test]
    fn shutdown_preserves_identifiers_for_late_callbacks() {
        STATE.with(|state| {
            let mut state = state.borrow_mut();
            state.next_ticket = 82;
            state.next_token = 91;
        });
        unsafe {
            shutdown();
        }
        STATE.with(|state| {
            let state = state.borrow();
            assert_eq!(82, state.next_ticket);
            assert_eq!(91, state.next_token);
        });
    }

    #[test]
    fn upload_uses_post_and_exact_length_reader() {
        objc2::rc::autoreleasepool(|_| unsafe {
            let url = NSString::from_str("sharpite://localhost/_sharpite/upload/ticket");
            let url: *mut AnyObject = msg_send![class!(NSURL), URLWithString: &*url];
            let request: *mut AnyObject =
                msg_send![class!(NSMutableURLRequest), requestWithURL: url];
            let post = NSString::from_str("POST");
            let _: () = msg_send![request, setHTTPMethod: &*post];
            let body: *mut AnyObject =
                msg_send![class!(NSData), dataWithBytes: b"abc".as_ptr(), length: 3usize];
            let _: () = msg_send![request, setHTTPBody: body];
            TEST_REQUEST.with(|value| value.set(request));
            TEST_RESPONSE.with(|value| value.set(0));
            TEST_FINISHED.with(|value| value.set(0));
            TEST_UPLOAD_OK.with(|value| value.set(false));
            let task: *mut AnyObject = msg_send![task_class(), new];
            configure_callbacks(None, Some(test_upload));
            open_window(27);
            start(27, task);
            assert!(TEST_UPLOAD_OK.with(Cell::get));
            assert_eq!(1, TEST_RESPONSE.with(Cell::get));
            assert_eq!(1, TEST_FINISHED.with(Cell::get));
            assert!(!STATE.with(|state| state.borrow().tasks.contains_key(&(27, task as usize))));
            objc_release(task);
            shutdown();
            TEST_REQUEST.with(|value| value.set(ptr::null_mut()));
        });
    }

    #[test]
    fn streamed_upload_requires_exact_length() {
        objc2::rc::autoreleasepool(|_| unsafe {
            let url = NSString::from_str("sharpite://localhost/_sharpite/upload/ticket");
            let url: *mut AnyObject = msg_send![class!(NSURL), URLWithString: &*url];
            for expected in [2, 3, 4] {
                let request: *mut AnyObject =
                    msg_send![class!(NSMutableURLRequest), requestWithURL: url];
                let data: *mut AnyObject =
                    msg_send![class!(NSData), dataWithBytes: b"abc".as_ptr(), length: 3usize];
                let stream: *mut AnyObject =
                    msg_send![class!(NSInputStream), inputStreamWithData: data];
                let _: () = msg_send![request, setHTTPBodyStream: stream];
                let mut bytes = [0u8; 4];
                let result = read_upload(request.cast(), bytes.as_mut_ptr().cast(), expected);
                assert_eq!(i32::from(expected == 3), result);
                if expected == 3 {
                    assert_eq!(b"abc", &bytes[..3]);
                }
            }
        });
    }
}
