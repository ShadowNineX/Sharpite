//! Host-only operations on the current WebView2 profile's cookie manager.
use super::{string, window, wv, Window};
use crate::profile_cookies::{Cookie, Reply, E_FAIL};
use std::{
    ffi::{c_char, CStr, CString},
    ptr,
    rc::Weak,
};
use webview2_com::Microsoft::Web::WebView2::Win32::*;
use windows::core::{Interface, BOOL, HSTRING, PCWSTR};

const MAX_EXACT_SECONDS: i64 = 1 << 53;

unsafe fn input<'a>(value: *const c_char) -> Option<&'a str> {
    if value.is_null() {
        return None;
    }
    CStr::from_ptr(value).to_str().ok()
}

unsafe fn native_cookie(
    cookie: &ICoreWebView2Cookie,
    ticket: i64,
    reply: Reply,
) -> Result<bool, i32> {
    let name = string(|p| cookie.Name(p)).map_err(|e| e.code().0)?;
    let value = string(|p| cookie.Value(p)).map_err(|e| e.code().0)?;
    let domain = string(|p| cookie.Domain(p)).map_err(|e| e.code().0)?;
    let path = string(|p| cookie.Path(p)).map_err(|e| e.code().0)?;
    let name = CString::new(name).map_err(|_| E_FAIL)?;
    let value = CString::new(value).map_err(|_| E_FAIL)?;
    let domain = CString::new(domain).map_err(|_| E_FAIL)?;
    let path = CString::new(path).map_err(|_| E_FAIL)?;
    let mut secure = BOOL(0);
    let mut http_only = BOOL(0);
    let mut session = BOOL(0);
    let mut same_site = COREWEBVIEW2_COOKIE_SAME_SITE_KIND::default();
    cookie.IsSecure(&mut secure).map_err(|e| e.code().0)?;
    cookie.IsHttpOnly(&mut http_only).map_err(|e| e.code().0)?;
    cookie.IsSession(&mut session).map_err(|e| e.code().0)?;
    cookie.SameSite(&mut same_site).map_err(|e| e.code().0)?;
    let same_site = match same_site {
        COREWEBVIEW2_COOKIE_SAME_SITE_KIND_NONE => 1,
        COREWEBVIEW2_COOKIE_SAME_SITE_KIND_LAX => 2,
        COREWEBVIEW2_COOKIE_SAME_SITE_KIND_STRICT => 3,
        _ => return Err(E_FAIL),
    };
    let expires = if session.as_bool() {
        i64::MIN
    } else {
        let mut seconds = 0.0;
        cookie.Expires(&mut seconds).map_err(|e| e.code().0)?;
        if !seconds.is_finite() || !(0.0..=MAX_EXACT_SECONDS as f64).contains(&seconds) {
            return Err(E_FAIL);
        }
        seconds.floor() as i64
    };
    let record = Cookie {
        name: name.as_ptr(),
        value: value.as_ptr(),
        domain: domain.as_ptr(),
        path: path.as_ptr(),
        expires,
        secure: i32::from(secure.as_bool()),
        http_only: i32::from(http_only.as_bool()),
        same_site,
    };
    Ok(reply(ticket, &record, 0) != 0)
}

unsafe fn list_done(
    window: Weak<Window>,
    result: windows::core::Result<()>,
    list: Option<ICoreWebView2CookieList>,
    ticket: i64,
    reply: Reply,
) {
    let status = (|| -> Result<(), i32> {
        result.map_err(|e| e.code().0)?;
        if !window.upgrade().is_some_and(|w| w.active()) {
            return Err(E_FAIL);
        }
        let list = list.ok_or(E_FAIL)?;
        let mut count = 0;
        list.Count(&mut count).map_err(|e| e.code().0)?;
        for index in 0..count {
            if !window.upgrade().is_some_and(|w| w.active()) {
                return Err(E_FAIL);
            }
            let cookie = list.GetValueAtIndex(index).map_err(|e| e.code().0)?;
            if !native_cookie(&cookie, ticket, reply)? {
                break;
            }
        }
        Ok(())
    })()
    .err()
    .unwrap_or(0);
    reply(ticket, ptr::null(), status);
}

struct CookieIdentity {
    name: String,
    domain: String,
    path: String,
}

impl CookieIdentity {
    unsafe fn matches(&self, cookie: &ICoreWebView2Cookie) -> windows::core::Result<bool> {
        Ok(string(|p| cookie.Name(p))? == self.name
            && string(|p| cookie.Domain(p))?.eq_ignore_ascii_case(&self.domain)
            && string(|p| cookie.Path(p))? == self.path)
    }

    unsafe fn visit(
        &self,
        list: ICoreWebView2CookieList,
        mut matching: impl FnMut(&ICoreWebView2Cookie) -> windows::core::Result<()>,
    ) -> windows::core::Result<()> {
        let mut count = 0;
        list.Count(&mut count)?;
        for index in 0..count {
            let cookie = list.GetValueAtIndex(index)?;
            if self.matches(&cookie)? {
                matching(&cookie)?;
            }
        }
        Ok(())
    }
}

unsafe fn delete_exact(
    window: Weak<Window>,
    manager: ICoreWebView2CookieManager,
    identity: CookieIdentity,
    ticket: i64,
    reply: Reply,
) -> i32 {
    let delete_manager = manager.clone();
    let list_handler = wv::GetCookiesCompletedHandler::create(Box::new(move |result, list| {
        let status = (|| -> Result<(), i32> {
            result.map_err(|error| error.code().0)?;
            if !window.upgrade().is_some_and(|w| w.active()) {
                return Err(E_FAIL);
            }
            identity
                .visit(list.ok_or(E_FAIL)?, |cookie| {
                    delete_manager.DeleteCookie(cookie)
                })
                .map_err(|error| error.code().0)
        })();
        reply(ticket, ptr::null(), status.err().unwrap_or(0));
        Ok(())
    }));
    manager.GetCookies(PCWSTR::null(), &list_handler).is_ok() as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_cookies(
    id: i32,
    operation: i32,
    url: *const c_char,
    cookie: *const Cookie,
    ticket: i64,
    reply: Option<Reply>,
) -> i32 {
    let Some(reply) = reply else { return 0 };
    let Some(window) = window(id) else { return 0 };
    let Some(web) = window.web() else { return 0 };
    let Ok(manager) = web
        .cast::<ICoreWebView2_2>()
        .and_then(|web| web.CookieManager())
    else {
        return 0;
    };
    if operation == 1 {
        let uri = if url.is_null() {
            None
        } else {
            match input(url) {
                Some(value) if !value.is_empty() => Some(HSTRING::from(value)),
                _ => return 0,
            }
        };
        let weak = std::rc::Rc::downgrade(&window);
        let handler = wv::GetCookiesCompletedHandler::create(Box::new(move |result, list| {
            list_done(weak, result, list, ticket, reply);
            Ok(())
        }));
        return match uri {
            Some(ref value) => manager.GetCookies(value, &handler),
            None => manager.GetCookies(PCWSTR::null(), &handler),
        }
        .is_ok() as i32;
    }
    let Some(cookie) = cookie.as_ref() else {
        return 0;
    };
    let (Some(name), Some(domain), Some(path)) =
        (input(cookie.name), input(cookie.domain), input(cookie.path))
    else {
        return 0;
    };
    if name.is_empty() || domain.is_empty() || path.is_empty() {
        return 0;
    }
    if operation == 3 {
        return delete_exact(
            std::rc::Rc::downgrade(&window),
            manager,
            CookieIdentity {
                name: name.into(),
                domain: domain.into(),
                path: path.into(),
            },
            ticket,
            reply,
        );
    }
    let name = HSTRING::from(name);
    let domain = HSTRING::from(domain);
    let path = HSTRING::from(path);
    let result = match operation {
        2 => {
            let Some(value) = input(cookie.value) else {
                return 0;
            };
            if !matches!(cookie.secure, 0 | 1)
                || !matches!(cookie.http_only, 0 | 1)
                || !matches!(cookie.same_site, 0..=3)
                || (cookie.same_site == 1 && cookie.secure == 0)
                || (cookie.expires != i64::MIN
                    && !(0..=MAX_EXACT_SECONDS).contains(&cookie.expires))
            {
                return 0;
            }
            manager
                .CreateCookie(&name, &HSTRING::from(value), &domain, &path)
                .and_then(|created| {
                    created.SetIsSecure(cookie.secure != 0)?;
                    created.SetIsHttpOnly(cookie.http_only != 0)?;
                    if cookie.expires != i64::MIN {
                        created.SetExpires(cookie.expires as f64)?;
                    }
                    let same_site = match cookie.same_site {
                        1 => Some(COREWEBVIEW2_COOKIE_SAME_SITE_KIND_NONE),
                        2 => Some(COREWEBVIEW2_COOKIE_SAME_SITE_KIND_LAX),
                        3 => Some(COREWEBVIEW2_COOKIE_SAME_SITE_KIND_STRICT),
                        _ => None,
                    };
                    if let Some(value) = same_site {
                        created.SetSameSite(value)?;
                    }
                    manager.AddOrUpdateCookie(&created)
                })
        }
        _ => return 0,
    };
    reply(
        ticket,
        ptr::null(),
        result.err().map_or(0, |error| error.code().0),
    );
    1
}
