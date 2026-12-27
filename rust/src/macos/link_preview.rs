//! Per-window policy staged before WKWebView construction and navigation.
use super::entry;
use objc2::{
    msg_send,
    runtime::{AnyObject, Bool},
    sel,
};
use std::{cell::RefCell, collections::HashSet};

thread_local! {
    static DISABLED: RefCell<HashSet<i32>> = RefCell::new(HashSet::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_link_preview_prepare(id: i32) -> i32 {
    if id <= 0 || entry(id).is_some() {
        return 0;
    }
    DISABLED.with_borrow_mut(|ids| ids.insert(id) as i32)
}

#[no_mangle]
pub extern "C" fn sp_mac_link_preview_cancel(id: i32) {
    DISABLED.with_borrow_mut(|ids| {
        ids.remove(&id);
    });
}

pub(super) fn disabled(id: i32) -> bool {
    DISABLED.with_borrow(|ids| ids.contains(&id))
}

pub(super) unsafe fn apply(view: *mut AnyObject) -> bool {
    let setter: Bool = msg_send![view, respondsToSelector: sel!(setAllowsLinkPreview:)];
    let getter: Bool = msg_send![view, respondsToSelector: sel!(allowsLinkPreview)];
    if !setter.as_bool() || !getter.as_bool() {
        return false;
    }
    let _: () = msg_send![view, setAllowsLinkPreview: Bool::NO];
    let allowed: Bool = msg_send![view, allowsLinkPreview];
    !allowed.as_bool()
}
