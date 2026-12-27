//! Opt-in WKWebView navigation/download policy. Ordinary delegates are unchanged.
use super::{delegate, entry, is_quitting, owner};
use block2::{DynBlock, RcBlock};
use objc2::{
    class, msg_send,
    runtime::{AnyClass, AnyObject, Bool, ClassBuilder, Sel},
    sel,
};
use objc2_foundation::{NSOperatingSystemVersion, NSString};
use std::{cell::RefCell, collections::HashSet, ffi::CStr, sync::OnceLock};

type Obj = *mut AnyObject;

thread_local! {
    static BLOCKED: RefCell<HashSet<i32>> = RefCell::new(HashSet::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_block_downloads_prepare(id: i32) -> i32 {
    if id <= 0 || entry(id).is_some() || !supported() {
        return 0;
    }
    BLOCKED.with_borrow_mut(|ids| ids.insert(id) as i32)
}

pub(super) unsafe fn supported() -> bool {
    let process: Obj = msg_send![class!(NSProcessInfo), processInfo];
    let supported: Bool = msg_send![process, isOperatingSystemAtLeastVersion: NSOperatingSystemVersion {
        majorVersion: 11, minorVersion: 3, patchVersion: 0
    }];
    let selector: Bool = msg_send![class!(WKNavigationAction), instancesRespondToSelector: sel!(shouldPerformDownload)];
    supported.as_bool() && selector.as_bool()
}

#[no_mangle]
pub extern "C" fn sp_mac_block_downloads_cancel(id: i32) {
    BLOCKED.with_borrow_mut(|ids| {
        ids.remove(&id);
    });
}

pub(super) fn prepared(id: i32) -> bool {
    BLOCKED.with_borrow(|ids| ids.contains(&id))
}

pub(super) unsafe fn is_download_action(action: Obj) -> bool {
    if action.is_null() {
        return true;
    }
    let available: Bool = msg_send![action, respondsToSelector: sel!(shouldPerformDownload)];
    if !available.as_bool() {
        return true;
    }
    let download: Bool = msg_send![action, shouldPerformDownload];
    download.as_bool()
}

fn is_attachment(value: &str) -> bool {
    value
        .split(';')
        .next()
        .unwrap_or("")
        .trim()
        .eq_ignore_ascii_case("attachment")
}

pub(super) unsafe fn displayable_response(response: Obj) -> Option<bool> {
    if response.is_null() {
        return None;
    }
    let can_show: Bool = msg_send![response, canShowMIMEType];
    if !can_show.as_bool() {
        return Some(false);
    }
    let metadata: Obj = msg_send![response, response];
    if metadata.is_null() {
        return None;
    }
    let http: Bool = msg_send![metadata, isKindOfClass: class!(NSHTTPURLResponse)];
    if !http.as_bool() {
        return Some(true);
    }
    let name = NSString::from_str("Content-Disposition");
    let header: Obj = msg_send![metadata, valueForHTTPHeaderField: &*name];
    if header.is_null() {
        return Some(true);
    }
    let value: *const std::ffi::c_char = msg_send![header, UTF8String];
    if value.is_null() {
        return None;
    }
    Some(!is_attachment(CStr::from_ptr(value).to_str().ok()?))
}

unsafe fn allow_response(response: Obj) -> bool {
    displayable_response(response) == Some(true)
}

unsafe extern "C-unwind" fn response_policy(
    this: Obj,
    _: Sel,
    view: Obj,
    response: Obj,
    handler: &DynBlock<dyn Fn(isize)>,
) {
    let allowed = owner(this).is_some_and(|w| {
        !is_quitting() && w.view == view && w.block_downloads && allow_response(response)
    });
    handler.call((allowed as isize,));
}

unsafe extern "C-unwind" fn cancel_download(_: Obj, _: Sel, _: Obj, _: Obj, download: Obj) {
    // This delegate class is only used for opted-in windows, including stale callbacks.
    cancel(download);
}

pub(super) unsafe fn cancel(download: Obj) {
    if download.is_null() {
        return;
    }
    let completion = RcBlock::new(|_: Obj| {});
    let _: () = msg_send![download, cancel: &*completion];
}

pub(super) unsafe fn delegate_class() -> &'static AnyClass {
    static CLASS: OnceLock<&AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut b = ClassBuilder::new(
            c"SharpiteDownloadBlockedDelegate",
            delegate::delegate_class(),
        )
        .unwrap();
        b.add_method(
            sel!(webView:decidePolicyForNavigationResponse:decisionHandler:),
            response_policy as unsafe extern "C-unwind" fn(_, _, _, _, _),
        );
        for selector in [
            sel!(webView:navigationAction:didBecomeDownload:),
            sel!(webView:navigationResponse:didBecomeDownload:),
        ] {
            b.add_method(
                selector,
                cancel_download as unsafe extern "C-unwind" fn(_, _, _, _, _),
            );
        }
        b.register()
    })
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe_decisions() {
    use std::{cell::Cell, ptr};

    thread_local! {
        static METADATA: Cell<Obj> = const { Cell::new(ptr::null_mut()) };
        static CAN_SHOW: Cell<bool> = const { Cell::new(true) };
        static DOWNLOAD: Cell<bool> = const { Cell::new(false) };
    }
    unsafe extern "C-unwind" fn metadata(_: Obj, _: Sel) -> Obj {
        METADATA.get()
    }
    unsafe extern "C-unwind" fn can_show(_: Obj, _: Sel) -> Bool {
        Bool::new(CAN_SHOW.get())
    }
    unsafe extern "C-unwind" fn download(_: Obj, _: Sel) -> Bool {
        Bool::new(DOWNLOAD.get())
    }

    let mut b = ClassBuilder::new(c"SharpiteDownloadPolicyProbe", class!(NSObject)).unwrap();
    b.add_method(
        sel!(response),
        metadata as unsafe extern "C-unwind" fn(_, _) -> _,
    );
    b.add_method(
        sel!(canShowMIMEType),
        can_show as unsafe extern "C-unwind" fn(_, _) -> _,
    );
    b.add_method(
        sel!(shouldPerformDownload),
        download as unsafe extern "C-unwind" fn(_, _) -> _,
    );
    let object: Obj = msg_send![b.register(), new];
    assert!(!object.is_null());
    assert!(!is_download_action(object));
    DOWNLOAD.set(true);
    assert!(is_download_action(object));
    assert!(is_download_action(ptr::null_mut()));
    DOWNLOAD.set(false);
    let url: Obj = msg_send![class!(NSURL), URLWithString: &*NSString::from_str("https://example.invalid/test")];
    let key = NSString::from_str("Content-Disposition");
    for (value, expected) in [
        ("attachment; filename=demo.txt", false),
        ("inline; filename=attachment.txt", true),
    ] {
        let value = NSString::from_str(value);
        let headers: Obj =
            msg_send![class!(NSDictionary), dictionaryWithObject: &*value, forKey: &*key];
        let response: Obj = msg_send![class!(NSHTTPURLResponse), alloc];
        let response: Obj = msg_send![response, initWithURL: url, statusCode: 200isize,
            HTTPVersion: &*NSString::from_str("HTTP/1.1"), headerFields: headers];
        assert!(!response.is_null());
        METADATA.set(response);
        assert_eq!(allow_response(object), expected);
        CAN_SHOW.set(false);
        assert!(!allow_response(object));
        CAN_SHOW.set(true);
        METADATA.set(ptr::null_mut());
        let _: () = msg_send![response, release];
    }
    let _: () = msg_send![object, release];
}

#[cfg(test)]
mod tests {
    use super::is_attachment;

    #[test]
    fn matches_only_attachment_disposition_type() {
        assert!(is_attachment("attachment"));
        assert!(is_attachment(" ATTACHMENT ; filename=\"photo.png\""));
        assert!(!is_attachment("inline; filename=\"attachment.txt\""));
        assert!(!is_attachment("attachment-extra"));
        assert!(!is_attachment(""));
    }
}
