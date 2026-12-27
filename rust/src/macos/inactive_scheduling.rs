//! Opt-in WKPreferences policy for idle webviews detached from the view hierarchy.
use super::entry;
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
    sel,
};
use objc2_foundation::NSOperatingSystemVersion;
use std::{cell::RefCell, collections::HashMap};

thread_local! {
    static POLICIES: RefCell<HashMap<i32, i32>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_inactive_scheduling_prepare(id: i32, policy: i32) -> i32 {
    if id <= 0 || !(0..=2).contains(&policy) || entry(id).is_some() {
        return 0;
    }
    let process: *mut AnyObject = msg_send![class!(NSProcessInfo), processInfo];
    let available: Bool = msg_send![process, isOperatingSystemAtLeastVersion: NSOperatingSystemVersion {
        majorVersion: 14, minorVersion: 0, patchVersion: 0
    }];
    let setter: Bool = msg_send![class!(WKPreferences), instancesRespondToSelector: sel!(setInactiveSchedulingPolicy:)];
    let getter: Bool = msg_send![class!(WKPreferences), instancesRespondToSelector: sel!(inactiveSchedulingPolicy)];
    if !available.as_bool() || !setter.as_bool() || !getter.as_bool() {
        return 0;
    }
    POLICIES.with_borrow_mut(|policies| {
        if policies.contains_key(&id) {
            return 0;
        }
        policies.insert(id, policy);
        1
    })
}

#[no_mangle]
pub extern "C" fn sp_mac_inactive_scheduling_cancel(id: i32) {
    POLICIES.with_borrow_mut(|policies| {
        policies.remove(&id);
    });
}

pub(super) fn requested(id: i32) -> Option<i32> {
    POLICIES.with_borrow(|policies| policies.get(&id).copied())
}

pub(super) unsafe fn apply(config: *mut AnyObject, policy: i32) -> bool {
    let preferences: *mut AnyObject = msg_send![config, preferences];
    if preferences.is_null() || !(0..=2).contains(&policy) {
        return false;
    }
    let setter: Bool =
        msg_send![preferences, respondsToSelector: sel!(setInactiveSchedulingPolicy:)];
    let getter: Bool = msg_send![preferences, respondsToSelector: sel!(inactiveSchedulingPolicy)];
    if !setter.as_bool() || !getter.as_bool() {
        return false;
    }
    let _: () = msg_send![preferences, setInactiveSchedulingPolicy: policy as isize];
    let actual: isize = msg_send![preferences, inactiveSchedulingPolicy];
    actual == policy as isize
}
