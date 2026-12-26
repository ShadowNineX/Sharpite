//! Asynchronous CEF resource bridge. Registry and per-request state share one lock order:
//! registry first, then state; no CEF callback or transport emission occurs under either lock.
use crate::wire::{self, Frame};
use cef::*;
use std::{
    collections::HashMap,
    sync::{
        atomic::{AtomicBool, AtomicI32, Ordering},
        Arc, Mutex, OnceLock,
    },
};

pub const FILE_ORIGIN: &str = "https://sharpite-assets.localhost/";
pub fn is_upload(url: &str) -> bool {
    url.starts_with("https://sharpite.localhost/_sharpite/upload/")
}
pub fn is_binary(url: &str) -> bool {
    is_upload(url) || url.starts_with("https://sharpite.localhost/_sharpite/binary/")
}

// CEF callbacks are reference-counted across threads. Open completion is permitted from
// the reader thread; read completion is called on the CEF IO thread by the caller.
struct SendCallback(Callback);
unsafe impl Send for SendCallback {}
struct SendReadCallback(ResourceReadCallback);
unsafe impl Send for SendReadCallback {}
// Match the native CefRefPtr<Resource> held for pending opens and reads. The
// generated Handler clone takes one CEF reference; release it outside locks.
struct KeepHandler(Handler);
unsafe impl Send for KeepHandler {}
impl Drop for KeepHandler {
    fn drop(&mut self) {
        unsafe {
            cef::rc::Rc::release(&self.0);
        }
    }
}
struct Data {
    ticket: i32,
    status: i32,
    mime: String,
    headers: String,
    content: Vec<u8>,
    length: i64,
    offset: i64,
    callback: Option<SendCallback>,
    read_callback: Option<SendReadCallback>,
    pending_owner: Option<KeepHandler>,
    read_owner: Option<KeepHandler>,
    read_buffer: usize,
    read_size: usize,
}
struct Shared {
    window: i32,
    file: bool,
    middleware: bool,
    released: AtomicBool,
    data: Mutex<Data>,
}
impl Shared {
    fn new(window: i32, file: bool, middleware: bool) -> Self {
        Self {
            window,
            file,
            middleware,
            released: AtomicBool::new(false),
            data: Mutex::new(Data {
                ticket: 0,
                status: 404,
                mime: String::new(),
                headers: String::new(),
                content: Vec::new(),
                length: -1,
                offset: 0,
                callback: None,
                read_callback: None,
                pending_owner: None,
                read_owner: None,
                read_buffer: 0,
                read_size: 0,
            }),
        }
    }
    fn release(&self, ticket: i32) {
        if !self.released.swap(true, Ordering::AcqRel) {
            wire::emit(
                wire::ASSET_BODY_RELEASE,
                self.window,
                "",
                Vec::new(),
                ticket,
            );
        }
    }
    fn cancel(&self) {
        let (ticket, pending, streaming, callback, read_callback, pending_owner, read_owner) = {
            let mut registry = registry().lock().unwrap_or_else(|e| e.into_inner());
            let mut data = self.data.lock().unwrap_or_else(|e| e.into_inner());
            let ticket = data.ticket;
            let pending = registry.pending.remove(&ticket).is_some();
            registry.reads.remove(&ticket);
            let callback = data.callback.take();
            let read_callback = data.read_callback.take();
            let pending_owner = data.pending_owner.take();
            let read_owner = data.read_owner.take();
            data.read_buffer = 0;
            (
                ticket,
                pending,
                data.length != -1,
                callback,
                read_callback,
                pending_owner,
                read_owner,
            )
        };
        if (self.file && pending) || streaming {
            self.release(ticket);
        }
        if self.middleware && pending {
            wire::emit(
                wire::ASSET_MIDDLEWARE_CANCEL,
                self.window,
                "",
                Vec::new(),
                ticket,
            );
        }
        drop((callback, read_callback, pending_owner, read_owner));
    }
}
impl Drop for Shared {
    fn drop(&mut self) {
        let (streaming, ticket) = {
            let d = self.data.lock().unwrap_or_else(|e| e.into_inner());
            (d.length != -1, d.ticket)
        };
        if streaming {
            self.release(ticket);
        }
    }
}
#[derive(Default)]
struct Registry {
    pending: HashMap<i32, Arc<Shared>>,
    reads: HashMap<i32, Arc<Shared>>,
}
fn registry() -> &'static Mutex<Registry> {
    static VALUE: OnceLock<Mutex<Registry>> = OnceLock::new();
    VALUE.get_or_init(|| Mutex::new(Registry::default()))
}
#[allow(deprecated)]
fn next_ticket() -> Option<i32> {
    static NEXT: AtomicI32 = AtomicI32::new(0);
    NEXT.fetch_update(Ordering::Relaxed, Ordering::Relaxed, |x| x.checked_add(1))
        .ok()
        .map(|x| x + 1)
}
fn read_headers(request: &Request) -> Option<String> {
    let mut values = CefStringMultimap::new();
    request.header_map(Some(&mut values));
    let mut headers = String::new();
    for (key, entries) in values {
        for value in entries {
            if key
                .len()
                .checked_add(value.len())?
                .checked_add(headers.len())?
                .checked_add(2)?
                > 32768
                || key.contains(['\r', '\n', ':'])
                || value.contains(['\r', '\n'])
            {
                return None;
            }
            headers.push_str(&key);
            headers.push(':');
            headers.push_str(&value);
            headers.push('\n');
        }
    }
    Some(headers)
}
fn read_body(post: Option<PostData>) -> Option<Vec<u8>> {
    const LIMIT: usize = 16 * 1024 * 1024;
    let Some(post) = post else {
        return Some(Vec::new());
    };
    if post.has_excluded_elements() != 0 {
        return None;
    }
    let count = post.element_count();
    let mut elements = Vec::new();
    elements.try_reserve_exact(count).ok()?;
    elements.resize_with(count, || None);
    post.elements(Some(&mut elements));
    let mut body = Vec::new();
    for element in elements {
        let element = element?;
        if element.get_type() != PostdataelementType::BYTES {
            return None;
        }
        let length = element.bytes_count();
        if length > LIMIT - body.len() {
            return None;
        }
        let offset = body.len();
        body.resize(offset + length, 0);
        if length != 0 && element.bytes(length, unsafe { body.as_mut_ptr().add(offset) }) != length
        {
            return None;
        }
    }
    Some(body)
}
fn decimal(text: &str, signed: bool) -> Option<i64> {
    let digits = if signed {
        text.strip_prefix('-').unwrap_or(text)
    } else {
        text
    };
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    text.parse().ok()
}
fn parse_response(text: &str) -> Option<(i32, String, i64, String)> {
    let (status, rest) = text.split_once('\n')?;
    let (mime, rest) = rest.split_once('\n')?;
    let (length, headers) = rest.split_once('\n')?;
    let status = decimal(status, false)?;
    let length = decimal(length, true)?;
    if !(200..=599).contains(&status) || length < -2 {
        return None;
    }
    Some((status as i32, mime.to_string(), length, headers.to_string()))
}
fn set_header(response: &Response, name: &str, value: &str) {
    response.set_header_by_name(
        Some(&CefString::from(name)),
        Some(&CefString::from(value)),
        1,
    );
}

wrap_resource_handler! {
    struct Handler {
        state: Arc<Shared>,
    }
    impl ResourceHandler {
        fn open(
            &self,
            request: Option<&mut Request>,
            handle_request: Option<&mut i32>,
            callback: Option<&mut Callback>,
        ) -> i32 {
            let (Some(request), Some(handle), Some(callback)) = (request, handle_request, callback)
            else {
                return 0;
            };
            *handle = 0;
            let url = CefString::from(&request.url()).to_string();
            let upload = is_upload(&url);
            let mut metadata = url.clone();
            let mut body = Vec::new();
            if self.state.middleware {
                let method = CefString::from(&request.method()).to_string();
                let headers = read_headers(request);
                let posted = read_body(request.post_data());
                if url.len() > 65536
                    || method.len() > 32
                    || method.contains(['\r', '\n'])
                    || headers.is_none()
                    || posted.is_none()
                {
                    self.state
                        .data
                        .lock()
                        .unwrap_or_else(|e| e.into_inner())
                        .status = 413;
                    *handle = 1;
                    return 1;
                }
                metadata.push('\n');
                metadata.push_str(&method);
                metadata.push('\n');
                metadata.push_str(&headers.unwrap());
                body = posted.unwrap();
            } else if upload {
                let Some(posted) = read_body(request.post_data()) else {
                    return 0;
                };
                body = posted;
            }
            if self.state.file {
                let method = CefString::from(&request.method()).to_string();
                let range = CefString::from(&request.header_by_name(Some(&CefString::from("Range"))))
                    .to_string();
                let origin = CefString::from(&request.header_by_name(Some(&CefString::from("Origin"))))
                    .to_string();
                if method
                    .len()
                    .saturating_add(range.len())
                    .saturating_add(origin.len())
                    .saturating_add(2)
                    > 8192
                    || method.contains(['\r', '\n'])
                    || range.contains(['\r', '\n'])
                    || origin.contains(['\r', '\n'])
                {
                    return 0;
                }
                body = format!("{method}\n{range}\n{origin}").into_bytes();
            }
            let ticket = {
                let mut registry = registry().lock().unwrap_or_else(|e| e.into_inner());
                if registry.pending.len() >= 256 {
                    return 0;
                }
                let Some(ticket) = next_ticket() else {
                    return 0;
                };
                let mut data = self.state.data.lock().unwrap_or_else(|e| e.into_inner());
                data.ticket = ticket;
                data.callback = Some(SendCallback(callback.clone()));
                data.pending_owner = Some(KeepHandler(self.clone()));
                registry.pending.insert(ticket, self.state.clone());
                ticket
            };
            let kind = if self.state.middleware {
                wire::ASSET_MIDDLEWARE
            } else if self.state.file {
                wire::FILE_ASSET
            } else if upload {
                wire::UPLOAD
            } else {
                wire::ASSET
            };
            if !wire::emit(kind, self.state.window, &metadata, body, ticket) {
                self.state.cancel();
                return 0;
            }
            1
        }
        fn response_headers(
            &self,
            response: Option<&mut Response>,
            length: Option<&mut i64>,
            _redirect: Option<&mut CefString>,
        ) {
            let Some(response) = response else {
                return;
            };
            let d = self.state.data.lock().unwrap_or_else(|e| e.into_inner());
            response.set_status(if self.state.file || self.state.middleware {
                d.status
            } else if d.mime.is_empty() {
                404
            } else {
                200
            });
            response.set_mime_type(Some(&CefString::from(if d.mime.is_empty() {
                "text/plain"
            } else {
                d.mime.split(';').next().unwrap_or("")
            })));
            if !self.state.middleware {
                if self.state.file && !d.mime.is_empty() {
                    set_header(response, "Content-Type", &d.mime);
                }
                set_header(response, "Cache-Control", "no-store");
                set_header(response, "X-Content-Type-Options", "nosniff");
                set_header(
                    response,
                    "Content-Security-Policy",
                    "frame-src 'none'; child-src 'none'; object-src 'none'; frame-ancestors 'none'",
                );
            }
            if self.state.file || self.state.middleware {
                let mut fields = if self.state.middleware {
                    Some(CefStringMultimap::new())
                } else {
                    None
                };
                if let Some(fields) = fields.as_mut() {
                    if !d.mime.is_empty() {
                        fields.append("Content-Type", &d.mime);
                    }
                }
                for line in d.headers.split_inclusive("\r\n") {
                    let Some(line) = line.strip_suffix("\r\n") else {
                        break;
                    };
                    if let Some((name, value)) = line.split_once(": ") {
                        if let Some(fields) = fields.as_mut() {
                            fields.append(name, value);
                        } else {
                            set_header(response, name, value);
                        }
                    }
                }
                if let Some(fields) = fields.as_mut() {
                    response.set_header_map(Some(fields));
                }
            }
            if let Some(length) = length {
                *length = if self.state.file || self.state.middleware {
                    -1
                } else {
                    d.content.len() as i64
                };
            }
        }
        fn skip(
            &self,
            bytes: i64,
            skipped: Option<&mut i64>,
            _callback: Option<&mut ResourceSkipCallback>,
        ) -> i32 {
            let Some(skipped) = skipped else {
                return 0;
            };
            let mut d = self.state.data.lock().unwrap_or_else(|e| e.into_inner());
            if ((self.state.file && d.status != 200) || (self.state.middleware && d.status == 206))
                && bytes >= 0
            {
                *skipped = bytes;
                return 1;
            }
            let length = if d.length == -2 {
                i64::MAX
            } else if d.length >= 0 {
                d.length
            } else {
                d.content.len() as i64
            };
            if bytes < 0 || d.offset > length || bytes > length - d.offset {
                *skipped = -328;
                return 0;
            }
            *skipped = bytes;
            d.offset += bytes;
            1
        }
        fn read(
            &self,
            buffer: *mut u8,
            size: i32,
            count: Option<&mut i32>,
            callback: Option<&mut ResourceReadCallback>,
        ) -> i32 {
            let Some(count) = count else {
                return 0;
            };
            *count = 0;
            if size <= 0 || buffer.is_null() {
                return 0;
            }
            let mut registry = registry().lock().unwrap_or_else(|e| e.into_inner());
            let mut d = self.state.data.lock().unwrap_or_else(|e| e.into_inner());
            if d.length != -1 {
                let remaining = if d.length < 0 {
                    i64::MAX - d.offset
                } else {
                    d.length - d.offset
                };
                let requested = (size as i64).min(65536).min(remaining);
                if requested <= 0 {
                    return 0;
                }
                let Some(callback) = callback else {
                    *count = -2;
                    return 0;
                };
                let ticket = d.ticket;
                if self.state.released.load(Ordering::Acquire) || registry.reads.contains_key(&ticket) {
                    *count = -2;
                    return 0;
                }
                d.read_buffer = buffer as usize;
                d.read_size = requested as usize;
                d.read_callback = Some(SendReadCallback(callback.clone()));
                d.read_owner = Some(KeepHandler(self.clone()));
                registry.reads.insert(ticket, self.state.clone());
                let offset = d.offset;
                drop(d);
                drop(registry);
                if wire::emit(
                    wire::ASSET_BODY_READ,
                    self.state.window,
                    &format!("{offset} {requested}"),
                    Vec::new(),
                    ticket,
                ) {
                    return 1;
                }
                self.state.cancel();
                *count = -2;
                return 0;
            }
            if d.offset < 0 || d.offset as usize >= d.content.len() {
                return 0;
            }
            let n = (size as usize).min(d.content.len() - d.offset as usize);
            unsafe {
                std::ptr::copy_nonoverlapping(d.content.as_ptr().add(d.offset as usize), buffer, n);
            }
            d.offset += n as i64;
            *count = n as i32;
            1
        }
        fn cancel(&self) {
            self.state.cancel();
        }
    }
}
pub fn resource(id: i32, file: bool, middleware: bool) -> ResourceHandler {
    Handler::new(Arc::new(Shared::new(id, file, middleware)))
}

pub fn complete(frame: Frame) {
    let (state, callback, owner) = {
        let mut registry = registry().lock().unwrap_or_else(|e| e.into_inner());
        let Some(state) = registry.pending.get(&frame.number).cloned() else {
            return;
        };
        if state.window != frame.window {
            return;
        }
        let mut d = state.data.lock().unwrap_or_else(|e| e.into_inner());
        if state.file || state.middleware {
            if let Some((status, mime, length, headers)) = parse_response(&frame.text) {
                d.status = status;
                d.mime = mime;
                d.length = length;
                d.headers = headers;
            }
        } else {
            d.mime = frame.text;
        }
        d.content = frame.data;
        let callback = d.callback.take();
        let owner = d.pending_owner.take();
        registry.pending.remove(&frame.number);
        drop(d);
        (state, callback, owner)
    };
    if let Some(callback) = callback {
        callback.0.cont();
    }
    drop((owner, state));
}
pub fn complete_read(frame: Frame) {
    let result = {
        let mut registry = registry().lock().unwrap_or_else(|e| e.into_inner());
        let Some(state) = registry.reads.get(&frame.number).cloned() else {
            return;
        };
        if state.window != frame.window {
            return;
        }
        let mut d = state.data.lock().unwrap_or_else(|e| e.into_inner());
        let mut count = -2;
        if frame.text.is_empty() && frame.data.len() <= d.read_size && d.read_buffer != 0 {
            count = frame.data.len() as i32;
            if count > 0 {
                unsafe {
                    std::ptr::copy_nonoverlapping(
                        frame.data.as_ptr(),
                        d.read_buffer as *mut u8,
                        count as usize,
                    );
                }
            }
            d.offset += count as i64;
        }
        d.read_buffer = 0;
        let callback = d.read_callback.take();
        let owner = d.read_owner.take();
        let release = count <= 0 || d.offset == d.length;
        registry.reads.remove(&frame.number);
        drop(d);
        (state, callback, owner, release, count)
    };
    let (state, callback, owner, release, count) = result;
    if release {
        state.release(frame.number);
    }
    if let Some(callback) = callback {
        callback.0.cont(count);
    }
    drop(owner);
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn routes_exact_origins() {
        assert!(is_upload("https://sharpite.localhost/_sharpite/upload/x"));
        assert!(is_binary("https://sharpite.localhost/_sharpite/binary/x"));
        assert!(!is_binary(
            "https://sharpite.localhost.evil/_sharpite/upload/x"
        ));
    }
    #[test]
    fn response_metadata_is_strict() {
        assert_eq!(
            parse_response("206\ntext/plain\n-2\nX: y\r\n"),
            Some((206, "text/plain".into(), -2, "X: y\r\n".into()))
        );
        for s in [
            "+200\nx\n1\n",
            "200 \nx\n1\n",
            "199\nx\n0\n",
            "600\nx\n0\n",
            "200\nx\n-3\n",
            "200\nx\n+1\n",
            "200\nx\n1",
        ] {
            assert!(parse_response(s).is_none(), "{s}");
        }
    }
    #[test]
    fn completion_matches_both_ticket_and_window() {
        let state = Arc::new(Shared::new(701, true, false));
        let ticket = next_ticket().unwrap();
        state.data.lock().unwrap().ticket = ticket;
        registry()
            .lock()
            .unwrap()
            .pending
            .insert(ticket, state.clone());
        complete(Frame {
            kind: 0,
            window: 702,
            number: ticket,
            text: "200\ntext/plain\n3\n".into(),
            data: vec![1, 2, 3],
        });
        assert!(registry().lock().unwrap().pending.contains_key(&ticket));
        complete(Frame {
            kind: 0,
            window: 701,
            number: ticket,
            text: "200\ntext/plain\n3\n".into(),
            data: vec![1, 2, 3],
        });
        assert!(!registry().lock().unwrap().pending.contains_key(&ticket));
        {
            let d = state.data.lock().unwrap();
            assert_eq!((d.status, d.length), (200, 3));
            assert_eq!(d.content, [1, 2, 3]);
        }
        state.cancel();
        assert!(state.released.load(Ordering::Acquire));
        state.cancel();
        wire::SENT.with_borrow(|frames| {
            assert_eq!(frames.len(), 1);
            assert_eq!(frames[0].kind, wire::ASSET_BODY_RELEASE);
            assert_eq!((frames[0].window, frames[0].number), (701, ticket));
        });
    }
}
