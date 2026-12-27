use super::*;
use crate::profile_cookies::{Cookie, Reply, E_FAIL};
use std::ffi::{CStr, CString};
use std::ptr::null;

type GetAll = unsafe extern "C" fn(
    *mut WebKitCookieManager,
    *mut GCancellable,
    GAsyncReadyCallback,
    gpointer,
);
type FinishAll = unsafe extern "C" fn(
    *mut WebKitCookieManager,
    *mut GAsyncResult,
    *mut *mut GError,
) -> *mut GList;

struct Request {
    operation: i32,
    ticket: i64,
    reply: Reply,
    finish_all: Option<FinishAll>,
    identity: Option<[CString; 3]>,
}

unsafe extern "C" fn found_for_delete(
    source: *mut GObject,
    result: *mut GAsyncResult,
    data: gpointer,
) {
    let request = Box::from_raw(data.cast::<Request>());
    let manager = source.cast::<WebKitCookieManager>();
    let mut error: *mut GError = null_mut();
    let list = request.finish_all.unwrap()(manager, result, &mut error);
    if !error.is_null() {
        g_error_free(error);
        g_list_free_full(list, Some(free_cookie));
        (request.reply)(request.ticket, null(), E_FAIL);
        return;
    }
    let identity = request.identity.as_ref().unwrap();
    let mut item = list;
    let mut found = null_mut();
    while !item.is_null() {
        let candidate = (*item).data.cast::<SoupCookie>();
        if !candidate.is_null()
            && g_strcmp0(soup_cookie_get_name(candidate), identity[0].as_ptr()) == 0
            && g_strcmp0(soup_cookie_get_domain(candidate), identity[1].as_ptr()) == 0
            && g_strcmp0(soup_cookie_get_path(candidate), identity[2].as_ptr()) == 0
        {
            found = candidate;
            break;
        }
        item = (*item).next;
    }
    if found.is_null() {
        g_list_free_full(list, Some(free_cookie));
        (request.reply)(request.ticket, null(), 0);
        return;
    }
    let request = Box::into_raw(request);
    // WebKit copies the SoupCookie while submitting this request. Keep the
    // full stored object through that call: constructing a name/domain/path
    // stub can return success without removing the stored cookie.
    webkit_cookie_manager_delete_cookie(
        manager,
        found,
        null_mut(),
        Some(completed),
        request.cast(),
    );
    g_list_free_full(list, Some(free_cookie));
}

unsafe extern "C" fn free_cookie(data: gpointer) {
    if !data.is_null() {
        soup_cookie_free(data.cast());
    }
}

unsafe fn emit(request: &Request, cookie: *mut SoupCookie) -> bool {
    let expires = soup_cookie_get_expires(cookie);
    let record = Cookie {
        name: soup_cookie_get_name(cookie),
        value: soup_cookie_get_value(cookie),
        domain: soup_cookie_get_domain(cookie),
        path: soup_cookie_get_path(cookie),
        expires: if expires.is_null() {
            i64::MIN
        } else {
            g_date_time_to_unix(expires)
        },
        secure: soup_cookie_get_secure(cookie),
        http_only: soup_cookie_get_http_only(cookie),
        same_site: match soup_cookie_get_same_site_policy(cookie) {
            SOUP_SAME_SITE_POLICY_NONE => 1,
            SOUP_SAME_SITE_POLICY_LAX => 2,
            SOUP_SAME_SITE_POLICY_STRICT => 3,
            _ => 0,
        },
    };
    (request.reply)(request.ticket, &record, 0) != 0
}

unsafe extern "C" fn completed(source: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let request = Box::from_raw(data.cast::<Request>());
    let manager = source.cast::<WebKitCookieManager>();
    let mut error: *mut GError = null_mut();
    let mut status = 0;
    if request.operation == 1 {
        let list = if let Some(finish) = request.finish_all {
            finish(manager, result, &mut error)
        } else {
            webkit_cookie_manager_get_cookies_finish(manager, result, &mut error)
        };
        if error.is_null() {
            let mut item = list;
            while !item.is_null() {
                let cookie = (*item).data.cast::<SoupCookie>();
                if !cookie.is_null() && !emit(&request, cookie) {
                    break;
                }
                item = (*item).next;
            }
        } else {
            status = E_FAIL;
        }
        g_list_free_full(list, Some(free_cookie));
    } else {
        let success = if request.operation == 2 {
            webkit_cookie_manager_add_cookie_finish(manager, result, &mut error)
        } else {
            webkit_cookie_manager_delete_cookie_finish(manager, result, &mut error)
        };
        if success == 0 || !error.is_null() {
            status = E_FAIL;
        }
    }
    if !error.is_null() {
        g_error_free(error);
    }
    (request.reply)(request.ticket, null(), status);
}

unsafe fn valid_text(value: *const c_char, allow_empty: bool) -> bool {
    !value.is_null() && (allow_empty || *value != 0) && g_utf8_validate(value, -1, null_mut()) != 0
}

unsafe fn make_cookie(record: &Cookie) -> *mut SoupCookie {
    if !valid_text(record.name, false)
        || !valid_text(record.domain, false)
        || !valid_text(record.path, false)
        || !valid_text(record.value, true)
        || !(0..=3).contains(&record.same_site)
    {
        return null_mut();
    }
    let cookie = soup_cookie_new(record.name, record.value, record.domain, record.path, -1);
    if cookie.is_null() {
        return null_mut();
    }
    if record.expires != i64::MIN {
        let expires = g_date_time_new_from_unix_utc(record.expires);
        if expires.is_null() {
            soup_cookie_free(cookie);
            return null_mut();
        }
        soup_cookie_set_expires(cookie, expires);
        g_date_time_unref(expires);
    }
    soup_cookie_set_secure(cookie, (record.secure != 0) as i32);
    soup_cookie_set_http_only(cookie, (record.http_only != 0) as i32);
    match record.same_site {
        1 => soup_cookie_set_same_site_policy(cookie, SOUP_SAME_SITE_POLICY_NONE),
        2 => soup_cookie_set_same_site_policy(cookie, SOUP_SAME_SITE_POLICY_LAX),
        3 => soup_cookie_set_same_site_policy(cookie, SOUP_SAME_SITE_POLICY_STRICT),
        _ => {} // Preserve the installed libsoup's default.
    }
    cookie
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
    let window = lookup(id);
    if window.is_null() || (*window).view.is_null() || QUITTING != 0 {
        return 0;
    }
    let context = webkit_web_view_get_context((*window).view);
    if context.is_null() {
        return 0;
    }
    let manager = webkit_web_context_get_cookie_manager(context);
    if manager.is_null() {
        return 0;
    }
    let mut start_all: Option<GetAll> = None;
    let mut finish_all: Option<FinishAll> = None;
    let mut native_cookie = null_mut();
    let mut identity = None;
    if operation == 3 {
        if cookie.is_null() {
            return 0;
        }
        let cookie = &*cookie;
        if !valid_text(cookie.name, false)
            || !valid_text(cookie.domain, false)
            || !valid_text(cookie.path, false)
        {
            return 0;
        }
        identity = Some([
            CStr::from_ptr(cookie.name).to_owned(),
            CStr::from_ptr(cookie.domain).to_owned(),
            CStr::from_ptr(cookie.path).to_owned(),
        ]);
    }
    match operation {
        1 if url.is_null() => {
            let start = libc::dlsym(
                libc::RTLD_DEFAULT,
                c"webkit_cookie_manager_get_all_cookies".as_ptr(),
            );
            let finish = libc::dlsym(
                libc::RTLD_DEFAULT,
                c"webkit_cookie_manager_get_all_cookies_finish".as_ptr(),
            );
            if start.is_null() || finish.is_null() {
                return 0;
            }
            start_all = Some(std::mem::transmute::<*mut c_void, GetAll>(start));
            finish_all = Some(std::mem::transmute::<*mut c_void, FinishAll>(finish));
        }
        1 => {
            if !valid_text(url, false) {
                return 0;
            }
            let Ok(uri) = CStr::from_ptr(url).to_str() else {
                return 0;
            };
            if !uri.starts_with("http://") && !uri.starts_with("https://") {
                return 0;
            }
        }
        2 => {
            if cookie.is_null() {
                return 0;
            }
            native_cookie = make_cookie(&*cookie);
            if native_cookie.is_null() {
                return 0;
            }
        }
        3 => {
            let start = libc::dlsym(
                libc::RTLD_DEFAULT,
                c"webkit_cookie_manager_get_all_cookies".as_ptr(),
            );
            let finish = libc::dlsym(
                libc::RTLD_DEFAULT,
                c"webkit_cookie_manager_get_all_cookies_finish".as_ptr(),
            );
            if start.is_null() || finish.is_null() {
                return 0;
            }
            start_all = Some(std::mem::transmute::<*mut c_void, GetAll>(start));
            finish_all = Some(std::mem::transmute::<*mut c_void, FinishAll>(finish));
        }
        _ => return 0,
    }
    let request = Box::into_raw(Box::new(Request {
        operation,
        ticket,
        reply,
        finish_all,
        identity,
    }));
    match operation {
        1 if start_all.is_some() => {
            start_all.unwrap()(manager, null_mut(), Some(completed), request.cast())
        }
        1 => webkit_cookie_manager_get_cookies(
            manager,
            url,
            null_mut(),
            Some(completed),
            request.cast(),
        ),
        2 => webkit_cookie_manager_add_cookie(
            manager,
            native_cookie,
            null_mut(),
            Some(completed),
            request.cast(),
        ),
        3 => start_all.unwrap()(manager, null_mut(), Some(found_for_delete), request.cast()),
        _ => unreachable!(),
    }
    if !native_cookie.is_null() {
        soup_cookie_free(native_cookie);
    }
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn soup_cookie_fields_and_expiration_are_converted() {
        unsafe {
            let mut input = Cookie {
                name: c"fixture".as_ptr(),
                value: c"value".as_ptr(),
                domain: c"example.test".as_ptr(),
                path: c"/fixture".as_ptr(),
                expires: i64::MIN,
                secure: 1,
                http_only: 1,
                same_site: 3,
            };
            let cookie = make_cookie(&input);
            assert!(!cookie.is_null());
            assert!(soup_cookie_get_expires(cookie).is_null());
            assert_ne!(soup_cookie_get_secure(cookie), 0);
            assert_ne!(soup_cookie_get_http_only(cookie), 0);
            assert_eq!(
                soup_cookie_get_same_site_policy(cookie),
                SOUP_SAME_SITE_POLICY_STRICT
            );
            soup_cookie_free(cookie);

            input.expires = 1_900_000_000;
            input.same_site = 1;
            let cookie = make_cookie(&input);
            assert!(!cookie.is_null());
            assert_eq!(
                g_date_time_to_unix(soup_cookie_get_expires(cookie)),
                input.expires
            );
            assert_eq!(
                soup_cookie_get_same_site_policy(cookie),
                SOUP_SAME_SITE_POLICY_NONE
            );
            soup_cookie_free(cookie);

            input.expires = i64::MAX;
            assert!(make_cookie(&input).is_null());
            input.value = null();
            assert!(make_cookie(&input).is_null());
        }
    }
}
