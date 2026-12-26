use super::*;
use std::ptr::{null, null_mut};
use windows::Win32::{System::Com::IStream, UI::Shell::SHCreateMemStream};

thread_local! {
    static REQUEST:Cell<sp_asset_request_fn>=const {Cell::new(None)};
    static MIDDLEWARE:Cell<bool>=const {Cell::new(false)};
    static ORIGINS:RefCell<Vec<String>>=const {RefCell::new(Vec::new())};
    static NEXT:Cell<i32>=const {Cell::new(0)};
}

pub(super) struct Pending {
    args: ICoreWebView2WebResourceRequestedEventArgs,
    env: ICoreWebView2Environment,
    deferral: ICoreWebView2Deferral,
}

impl Drop for Pending {
    fn drop(&mut self) {
        unsafe {
            let _ = self.deferral.Complete();
        }
    }
}

struct Reply<'a> {
    args: &'a ICoreWebView2WebResourceRequestedEventArgs,
    env: &'a ICoreWebView2Environment,
    binary: bool,
    sent: bool,
}

impl Reply<'_> {
    fn context(&mut self) -> *mut c_void {
        (self as *mut Self).cast()
    }

    unsafe fn empty(&mut self, status: i32) {
        let extra = if status == 413 {
            c"Content-Length: 0\r\n".as_ptr()
        } else {
            null()
        };
        reply(
            self.context(),
            status,
            c"text/plain".as_ptr(),
            extra,
            null(),
            0,
            null(),
        )
    }
}

unsafe extern "C" fn reply(
    ctx: *mut c_void,
    status: i32,
    mime: *const c_char,
    extra: *const c_char,
    bytes: *const c_void,
    length: i32,
    body: *const sp_asset_stream,
) {
    let owned = body.as_ref().copied().map(stream::Body);
    let Some(c) = ctx.cast::<Reply>().as_mut() else {
        return;
    };
    if c.sent || length < 0 || (bytes.is_null() && length != 0) {
        return;
    }
    c.sent = true;
    let stream = if let Some(body) = owned {
        Some(stream::open(body))
    } else if length == 0 {
        SHCreateMemStream(None)
    } else {
        SHCreateMemStream(Some(std::slice::from_raw_parts(
            bytes.cast(),
            length as usize,
        )))
    };
    let mime = utf8(mime);
    let mut headers = format!("Content-Type: {mime}\r\nX-Content-Type-Options: nosniff\r\n");
    if !extra.is_null() {
        headers.push_str(utf8(extra));
    } else {
        if c.binary {
            headers.push_str("Cache-Control: no-store\r\n");
        }
        if mime.starts_with("text/html") {
            headers.push_str("Content-Security-Policy: frame-src 'none'; child-src 'none'; object-src 'none'; frame-ancestors 'none'\r\n");
        }
    }
    let reason = match status {
        200 => "OK",
        206 => "Partial Content",
        204 => "No Content",
        _ => "Error",
    };
    if let Ok(response) = c.env.CreateWebResourceResponse(
        stream.as_ref(),
        status,
        &HSTRING::from(reason),
        &HSTRING::from(headers.as_str()),
    ) {
        let _ = c.args.SetResponse(&response);
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_asset_middleware(
    request: sp_asset_request_fn,
    _: sp_asset_cancel_fn,
    middleware: i32,
    names: *const c_char,
) {
    REQUEST.set(request);
    MIDDLEWARE.set(middleware != 0);
    ORIGINS.with_borrow_mut(|v| {
        *v = utf8(names)
            .lines()
            .filter(|name| !name.is_empty())
            .map(|name| format!("https://{name}.sharpite-resource.localhost/"))
            .collect()
    });
}

#[no_mangle]
pub unsafe extern "C" fn sp_asset_complete(
    id: i32,
    ticket: i32,
    status: i32,
    mime: *const c_char,
    headers: *const c_char,
    bytes: *const c_void,
    length: i32,
    body: *const sp_asset_stream,
) {
    let pending = window(id).and_then(|w| w.requests.borrow_mut().remove(&ticket));
    if let Some(p) = pending {
        let mut response = Reply {
            args: &p.args,
            env: &p.env,
            binary: false,
            sent: false,
        };
        reply(
            response.context(),
            status,
            mime,
            headers,
            bytes,
            length,
            body,
        );
    } else {
        drop(body.as_ref().copied().map(stream::Body));
    }
}

pub(super) unsafe fn filters(web: &ICoreWebView2) -> Result<()> {
    for filter in [
        "https://sharpite.localhost/*",
        "https://sharpite-assets.localhost/*",
    ] {
        web.AddWebResourceRequestedFilter(
            &HSTRING::from(filter),
            COREWEBVIEW2_WEB_RESOURCE_CONTEXT_ALL,
        )?;
    }
    for origin in ORIGINS.with_borrow(Clone::clone) {
        web.AddWebResourceRequestedFilter(
            &HSTRING::from((origin + "*").as_str()),
            COREWEBVIEW2_WEB_RESOURCE_CONTEXT_ALL,
        )?;
    }
    Ok(())
}

unsafe fn headers(request: &ICoreWebView2WebResourceRequest) -> Result<CString> {
    let iter = request.Headers()?.GetIterator()?;
    let mut has = BOOL::default();
    iter.HasCurrentHeader(&mut has)?;
    let mut text = String::new();
    while has.as_bool() {
        let (mut name, mut value) = (PWSTR::null(), PWSTR::null());
        let result = iter.GetCurrentHeader(&mut name, &mut value);
        let (name, value) = (wv::take_pwstr(name), wv::take_pwstr(value));
        result?;
        if text.len() + name.len() + value.len() + 2 > SP_ASSET_HEADER_LIMIT as usize {
            return Err(E_INVALIDARG.into());
        }
        text.push_str(&name);
        text.push(':');
        text.push_str(&value);
        text.push('\n');
        iter.MoveNext(&mut has)?;
    }
    CString::new(text).map_err(|_| E_INVALIDARG.into())
}

// S_OK + null means an empty request body. The typed Content() wrapper
// treats a null interface as an error, so preserve the HRESULT separately.
unsafe fn content(request: &ICoreWebView2WebResourceRequest) -> Result<Option<IStream>> {
    let mut raw = null_mut();
    (request.vtable().Content)(request.as_raw(), &mut raw).ok()?;
    Ok(if raw.is_null() {
        None
    } else {
        Some(IStream::from_raw(raw))
    })
}

unsafe fn body(request: &ICoreWebView2WebResourceRequest) -> Result<Vec<u8>> {
    let mut bytes = Vec::new();
    let Some(stream) = content(request)? else {
        return Ok(bytes);
    };
    let mut buf = [0u8; 16384];
    loop {
        let mut n = 0;
        stream
            .Read(buf.as_mut_ptr().cast(), buf.len() as u32, Some(&mut n))
            .ok()?;
        if n == 0 {
            return Ok(bytes);
        }
        if n as usize > buf.len() || bytes.len() + n as usize > SP_ASSET_REQUEST_BODY_LIMIT as usize
        {
            return Err(E_INVALIDARG.into());
        }
        bytes.extend_from_slice(&buf[..n as usize]);
    }
}

unsafe extern "C" fn read_upload(ctx: *mut c_void, bytes: *mut c_void, length: i32) -> i32 {
    if length < 0 || (bytes.is_null() && length != 0) {
        return 0;
    }
    let Some(request) = ctx.cast::<ICoreWebView2WebResourceRequest>().as_ref() else {
        return 0;
    };
    let stream = match content(request) {
        Ok(Some(s)) => s,
        Ok(None) => return (length == 0) as i32,
        Err(_) => return 0,
    };
    let mut done = 0;
    while done < length as u32 {
        let remaining = length as u32 - done;
        let mut count = 0;
        if stream
            .Read(bytes.byte_add(done as usize), remaining, Some(&mut count))
            .is_err()
            || count == 0
            || count > remaining
        {
            return 0;
        }
        done += count;
    }
    let mut extra = 0u8;
    let mut count = 0;
    (stream
        .Read((&mut extra as *mut u8).cast(), 1, Some(&mut count))
        .is_ok()
        && count == 0) as i32
}

pub(super) unsafe fn serve(
    w: &Window,
    env: &ICoreWebView2Environment,
    args: ICoreWebView2WebResourceRequestedEventArgs,
) -> Result<()> {
    let request = args.Request()?;
    let uri = string(|p| request.Uri(p))?;
    let u = CString::new(uri.as_str()).map_err(|_| E_INVALIDARG)?;
    let download = uri.starts_with("https://sharpite.localhost/_sharpite/binary/");
    let upload = uri.starts_with("https://sharpite.localhost/_sharpite/upload/");
    let file = uri.starts_with("https://sharpite-assets.localhost/");
    let mut response = Reply {
        args: &args,
        env,
        binary: download || upload,
        sent: false,
    };
    let asset = ASSETS.get().ok_or(E_UNEXPECTED)?;
    let verb = string(|p| request.Method(p))?;
    let method = CString::new(verb.as_str()).map_err(|_| E_INVALIDARG)?;
    if file {
        let header = |key: &str| {
            let value = request
                .Headers()
                .and_then(|h| string(|p| h.GetHeader(&HSTRING::from(key), p)))
                .unwrap_or_default();
            CString::new(value).unwrap_or_default()
        };
        let range = header("Range");
        let origin = header("Origin");
        asset(
            w.id,
            u.as_ptr(),
            method.as_ptr(),
            range.as_ptr(),
            origin.as_ptr(),
            response.context(),
            Some(reply),
        );
    } else if upload || (download && verb != "GET") {
        let accepted = upload
            && verb == "POST"
            && UPLOADS.get().is_some_and(|callback| {
                callback(
                    w.id,
                    u.as_ptr(),
                    std::ptr::from_ref(&request).cast_mut().cast(),
                    Some(read_upload),
                ) != 0
            });
        response.empty(if accepted { 200 } else { 404 });
    } else {
        let custom = ORIGINS.with_borrow(|origins| origins.iter().any(|o| uri.starts_with(o)));
        if let Some(callback) = REQUEST
            .get()
            .filter(|_| !download && (custom || MIDDLEWARE.get()))
        {
            let Ok((headers, bytes)) =
                headers(&request).and_then(|h| body(&request).map(|b| (h, b)))
            else {
                response.empty(413);
                return Ok(());
            };
            let deferral = args.GetDeferral()?;
            let ticket = NEXT.get().checked_add(1).unwrap_or(1);
            NEXT.set(ticket);
            if w.requests.borrow().contains_key(&ticket) {
                deferral.Complete()?;
                return Err(E_FAIL.into());
            }
            let pending = Pending {
                args,
                env: env.clone(),
                deferral,
            };
            w.requests.borrow_mut().insert(ticket, pending);
            callback(
                w.id,
                ticket,
                u.as_ptr(),
                method.as_ptr(),
                headers.as_ptr(),
                bytes.as_ptr().cast(),
                bytes.len() as i32,
            );
            return Ok(());
        }
        asset(
            w.id,
            u.as_ptr(),
            null(),
            null(),
            null(),
            response.context(),
            Some(reply),
        );
    }
    if !response.sent {
        response.empty(404);
    }
    Ok(())
}
