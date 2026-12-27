use super::entry;
use crate::profile_cookies::{Cookie, Reply, E_FAIL};
use block2::RcBlock;
use objc2::{
    class, msg_send,
    rc::Retained,
    runtime::{AnyObject, Bool},
};
use objc2_foundation::NSString;
use std::ffi::{c_char, CStr};
use std::ptr::null;

type Obj = *mut AnyObject;

struct Target {
    host: String,
    path: String,
    secure: bool,
}

unsafe fn utf8(text: Obj) -> *const c_char {
    if text.is_null() {
        return null();
    }
    msg_send![text, UTF8String]
}

unsafe fn copy(value: *const c_char) -> Option<String> {
    if value.is_null() {
        return None;
    }
    CStr::from_ptr(value).to_str().ok().map(str::to_owned)
}

unsafe fn target(url: *const c_char) -> Option<Target> {
    let url = NSString::from_str(&copy(url)?);
    let components: Obj = msg_send![class!(NSURLComponents), componentsWithString: &*url];
    if components.is_null() {
        return None;
    }
    let scheme: Obj = msg_send![components, scheme];
    let secure = match copy(utf8(scheme))?.to_ascii_lowercase().as_str() {
        "https" => true,
        "http" => false,
        _ => return None,
    };
    let host: Obj = msg_send![components, host];
    let host = copy(utf8(host))?.to_ascii_lowercase();
    if host.is_empty() {
        return None;
    }
    let path: Obj = msg_send![components, percentEncodedPath];
    let path = copy(utf8(path))
        .filter(|path| !path.is_empty())
        .unwrap_or_else(|| "/".to_owned());
    Some(Target { host, path, secure })
}

fn domain_matches(host: &str, domain: &str) -> bool {
    let host = host.to_ascii_lowercase();
    let domain = domain.to_ascii_lowercase();
    match domain.strip_prefix('.') {
        Some(suffix) => {
            host == suffix
                || host
                    .strip_suffix(suffix)
                    .is_some_and(|prefix| prefix.ends_with('.'))
        }
        None => host == domain,
    }
}

fn path_matches(url_path: &str, cookie_path: &str) -> bool {
    url_path == cookie_path
        || url_path
            .strip_prefix(cookie_path)
            .is_some_and(|suffix| cookie_path.ends_with('/') || suffix.starts_with('/'))
}

unsafe fn read_cookie(cookie: Obj) -> Cookie {
    let name: Obj = msg_send![cookie, name];
    let value: Obj = msg_send![cookie, value];
    let domain: Obj = msg_send![cookie, domain];
    let path: Obj = msg_send![cookie, path];
    let expiration: Obj = msg_send![cookie, expiresDate];
    let expires = if expiration.is_null() {
        i64::MIN
    } else {
        let seconds: f64 = msg_send![expiration, timeIntervalSince1970];
        seconds as i64
    };
    let secure: Bool = msg_send![cookie, isSecure];
    let http_only: Bool = msg_send![cookie, isHTTPOnly];
    let same_site: Obj = msg_send![cookie, sameSitePolicy];
    let same_site = copy(utf8(same_site)).as_deref().map_or(0, same_site_policy);
    Cookie {
        name: utf8(name),
        value: utf8(value),
        domain: utf8(domain),
        path: utf8(path),
        expires,
        secure: secure.as_bool() as i32,
        http_only: http_only.as_bool() as i32,
        same_site,
    }
}

fn same_site_policy(value: &str) -> i32 {
    if value.eq_ignore_ascii_case("none") {
        1
    } else if value.eq_ignore_ascii_case("lax") {
        2
    } else if value.eq_ignore_ascii_case("strict") {
        3
    } else {
        0
    }
}

unsafe fn list(store: Obj, url: *const c_char, ticket: i64, reply: Reply) -> i32 {
    let target = if url.is_null() {
        None
    } else {
        let Some(target) = target(url) else { return 0 };
        Some(target)
    };
    let done = RcBlock::new(move |cookies: Obj| {
        if cookies.is_null() {
            reply(ticket, null(), E_FAIL);
            return;
        }
        let count: usize = msg_send![cookies, count];
        for index in 0..count {
            let native: Obj = msg_send![cookies, objectAtIndex: index];
            let cookie = read_cookie(native);
            if let Some(target) = &target {
                let (Some(domain), Some(path)) = (copy(cookie.domain), copy(cookie.path)) else {
                    continue;
                };
                if (cookie.secure != 0 && !target.secure)
                    || !domain_matches(&target.host, &domain)
                    || !path_matches(&target.path, &path)
                {
                    continue;
                }
            }
            if reply(ticket, &cookie, 0) == 0 {
                break;
            }
        }
        reply(ticket, null(), 0);
    });
    let _: () = msg_send![store, getAllCookies: &*done];
    1
}

unsafe fn expires_header(seconds: i64) -> Option<String> {
    if !(-62135596800..=253402300799).contains(&seconds) {
        return None;
    }
    let date: Obj = msg_send![class!(NSDate), dateWithTimeIntervalSince1970: seconds as f64];
    let formatter: Obj = msg_send![class!(NSDateFormatter), new];
    let formatter = Retained::from_raw(formatter)?;
    let locale_id = NSString::from_str("en_US_POSIX");
    let locale: Obj = msg_send![class!(NSLocale), localeWithLocaleIdentifier: &*locale_id];
    let gmt: Obj = msg_send![class!(NSTimeZone), timeZoneForSecondsFromGMT: 0isize];
    let format = NSString::from_str("EEE, dd MMM yyyy HH:mm:ss 'GMT'");
    let _: () = msg_send![&*formatter, setLocale: locale];
    let _: () = msg_send![&*formatter, setTimeZone: gmt];
    let _: () = msg_send![&*formatter, setDateFormat: &*format];
    let result: Obj = msg_send![&*formatter, stringFromDate: date];
    copy(utf8(result))
}

unsafe fn make_cookie(input: &Cookie) -> Option<Obj> {
    let name = copy(input.name)?;
    let value = copy(input.value)?;
    let domain = copy(input.domain)?;
    let path = copy(input.path)?;
    let host = domain.strip_prefix('.').unwrap_or(&domain);
    if name.is_empty()
        || host.is_empty()
        || !path.starts_with('/')
        || name.contains('=')
        || [
            name.as_str(),
            value.as_str(),
            domain.as_str(),
            path.as_str(),
        ]
        .iter()
        .any(|field| field.bytes().any(|b| b.is_ascii_control() || b == b';'))
    {
        return None;
    }
    let scheme = if input.secure == 0 { "http" } else { "https" };
    let address = if host.contains(':') && !host.starts_with('[') {
        format!("{scheme}://[{host}]/")
    } else {
        format!("{scheme}://{host}/")
    };
    let address = NSString::from_str(&address);
    let url: Obj = msg_send![class!(NSURL), URLWithString: &*address];
    if url.is_null() {
        return None;
    }
    let mut header = format!("{name}={value}; Path={path}");
    if domain.starts_with('.') {
        header.push_str(&format!("; Domain={domain}"));
    }
    if input.secure != 0 {
        header.push_str("; Secure");
    }
    if input.http_only != 0 {
        header.push_str("; HttpOnly");
    }
    if input.expires != i64::MIN {
        header.push_str(&format!("; Expires={}", expires_header(input.expires)?));
    }
    header.push_str(match input.same_site {
        0 => "",
        1 => "; SameSite=None",
        2 => "; SameSite=Lax",
        3 => "; SameSite=Strict",
        _ => return None,
    });
    let key = NSString::from_str("Set-Cookie");
    let header = NSString::from_str(&header);
    let fields: Obj =
        msg_send![class!(NSDictionary), dictionaryWithObject: &*header, forKey: &*key];
    let parsed: Obj =
        msg_send![class!(NSHTTPCookie), cookiesWithResponseHeaderFields: fields, forURL: url];
    let cookie: Obj = msg_send![parsed, firstObject];
    if cookie.is_null() {
        return None;
    }
    let actual = read_cookie(cookie);
    let same_site_matches = input.same_site == 0 || actual.same_site == input.same_site;
    if actual.secure != input.secure
        || actual.http_only != input.http_only
        || actual.expires != input.expires
        || !same_site_matches
        || copy(actual.name).as_deref() != Some(&name)
        || copy(actual.value).as_deref() != Some(&value)
        || !copy(actual.domain).is_some_and(|actual| actual.eq_ignore_ascii_case(&domain))
        || copy(actual.path).as_deref() != Some(&path)
    {
        #[cfg(test)]
        eprintln!(
            "Foundation cookie flags: secure={}, HttpOnly={}, SameSite={}, persistent={}",
            actual.secure,
            actual.http_only,
            actual.same_site,
            actual.expires != i64::MIN
        );
        return None;
    }
    Some(cookie)
}

unsafe fn delete(store: Obj, input: &Cookie, ticket: i64, reply: Reply) -> i32 {
    let (Some(name), Some(domain), Some(path)) =
        (copy(input.name), copy(input.domain), copy(input.path))
    else {
        return 0;
    };
    let Some(store) = Retained::retain(store) else {
        return 0;
    };
    let held = store.clone();
    let done = RcBlock::new(move |cookies: Obj| {
        if cookies.is_null() {
            reply(ticket, null(), E_FAIL);
            return;
        }
        let count: usize = msg_send![cookies, count];
        for index in 0..count {
            let native: Obj = msg_send![cookies, objectAtIndex: index];
            let cookie = read_cookie(native);
            if copy(cookie.name).as_deref() != Some(&name)
                || !copy(cookie.domain).is_some_and(|d| d.eq_ignore_ascii_case(&domain))
                || copy(cookie.path).as_deref() != Some(&path)
            {
                continue;
            }
            let removed = RcBlock::new(move || {
                reply(ticket, null(), 0);
            });
            let _: () = msg_send![&*held, deleteCookie: native, completionHandler: &*removed];
            return;
        }
        reply(ticket, null(), 0);
    });
    let _: () = msg_send![&*store, getAllCookies: &*done];
    1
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
    let (Some(window), Some(reply)) = (entry(id), reply) else {
        return 0;
    };
    let configuration: Obj = msg_send![window.view, configuration];
    let data: Obj = msg_send![configuration, websiteDataStore];
    let store: Obj = msg_send![data, httpCookieStore];
    if store.is_null() {
        return 0;
    }
    if operation == 1 {
        return list(store, url, ticket, reply);
    }
    let Some(cookie) = cookie.as_ref() else {
        return 0;
    };
    if operation == 3 {
        return delete(store, cookie, ticket, reply);
    }
    if operation != 2 {
        return 0;
    }
    let Some(cookie) = make_cookie(cookie) else {
        return 0;
    };
    let complete = RcBlock::new(move || {
        reply(ticket, null(), 0);
    });
    let _: () = msg_send![store, setCookie: cookie, completionHandler: &*complete];
    1
}

#[cfg(test)]
mod tests {
    use super::{domain_matches, make_cookie, path_matches, same_site_policy, Cookie};
    use objc2::rc::autoreleasepool;

    #[test]
    fn url_scope_obeys_exact_hosts_and_path_segment_boundaries() {
        assert!(domain_matches("sub.example.test", ".example.test"));
        assert!(domain_matches("EXAMPLE.TEST", ".example.test"));
        assert!(!domain_matches("sub.example.test", "example.test"));
        assert!(!domain_matches("badexample.test", ".example.test"));
        assert!(path_matches("/one/sub", "/one"));
        assert!(path_matches("/one/sub", "/one/"));
        assert!(!path_matches("/one-other", "/one"));
        assert!(!path_matches("/one%2Fsub", "/one"));
    }

    #[test]
    fn foundation_policy_names_allow_ascii_case_variation() {
        assert_eq!(same_site_policy("none"), 1);
        assert_eq!(same_site_policy("Lax"), 2);
        assert_eq!(same_site_policy("strict"), 3);
        assert_eq!(same_site_policy(""), 0);
    }

    #[test]
    fn foundation_parses_cookie_security_attributes() {
        autoreleasepool(|_| unsafe {
            let input = Cookie {
                name: c"probe".as_ptr(),
                value: c"fixture".as_ptr(),
                domain: c".profile.example.test".as_ptr(),
                path: c"/controlled".as_ptr(),
                expires: i64::MIN,
                secure: 1,
                http_only: 1,
                same_site: 3,
            };
            assert!(make_cookie(&input).is_some());
        });
    }
}
