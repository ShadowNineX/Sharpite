//! Per-window opt-in for WKWebView magnification gestures.
use super::{entry, is_initialized, is_quitting};
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
    sel, MainThreadMarker,
};
use std::{
    cell::RefCell,
    collections::{hash_map::Entry, HashMap},
};

thread_local! {
    static PREPARED: RefCell<HashMap<i32, bool>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_magnification_prepare(id: i32, allowed: i32) -> i32 {
    if MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || id <= 0
        || !matches!(allowed, 0 | 1)
        || entry(id).is_some()
    {
        return 0;
    }
    let setter: Bool =
        msg_send![class!(WKWebView), instancesRespondToSelector: sel!(setAllowsMagnification:)];
    let getter: Bool =
        msg_send![class!(WKWebView), instancesRespondToSelector: sel!(allowsMagnification)];
    if !setter.as_bool() || !getter.as_bool() {
        return -1;
    }
    PREPARED.with_borrow_mut(|policies| match policies.entry(id) {
        Entry::Vacant(slot) => {
            slot.insert(allowed != 0);
            1
        }
        Entry::Occupied(_) => 0,
    })
}

#[no_mangle]
pub extern "C" fn sp_mac_magnification_cancel(id: i32) {
    PREPARED.with_borrow_mut(|policies| {
        policies.remove(&id);
    });
}

pub(super) unsafe fn apply_prepared(id: i32, view: *mut AnyObject) -> bool {
    let Some(allowed) = PREPARED.with_borrow_mut(|policies| policies.remove(&id)) else {
        return true;
    };
    let _: () = msg_send![view, setAllowsMagnification: Bool::new(allowed)];
    let actual: Bool = msg_send![view, allowsMagnification];
    actual.as_bool() == allowed
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::webview;
    use std::ptr::null;

    const ENABLED: i32 = 745;
    const DISABLED: i32 = 746;
    const DEFAULT: i32 = 747;
    assert_eq!(sp_mac_magnification_prepare(0, 1), 0);
    assert_eq!(sp_mac_magnification_prepare(ENABLED, 2), 0);
    assert_eq!(sp_mac_magnification_prepare(ENABLED, 1), 1);
    assert_eq!(sp_mac_magnification_prepare(ENABLED, 0), 0);
    assert_eq!(sp_mac_magnification_prepare(DISABLED, 0), 1);
    assert_eq!(sp_mac_magnification_prepare(DEFAULT, 1), 1);
    sp_mac_magnification_cancel(DEFAULT);
    for (id, allowed) in [(ENABLED, true), (DISABLED, false), (DEFAULT, false)] {
        assert_eq!(
            webview::sp_create_window(
                id,
                c"Sharpite magnification fixture".as_ptr(),
                300,
                180,
                c"about:blank".as_ptr(),
                null(),
                0,
                0,
                c"".as_ptr(),
                0,
            ),
            1
        );
        let w = entry(id).expect("magnification fixture window");
        let actual: Bool = msg_send![w.view, allowsMagnification];
        assert_eq!(actual.as_bool(), allowed, "fixture window {id}");
        assert_eq!(sp_mac_magnification_prepare(id, 1), 0);
        assert!(!PREPARED.with_borrow(|policies| policies.contains_key(&id)));
    }
    for id in [ENABLED, DISABLED, DEFAULT] {
        webview::sp_close(id);
    }
    println!("PASS: macOS WKWebView magnification startup, explicit settings and isolated native default");
}
