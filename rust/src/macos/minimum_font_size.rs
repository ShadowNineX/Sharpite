//! Opt-in minimum text size for a WKWebView's fresh preferences.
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
    static PREPARED: RefCell<HashMap<i32, f64>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_minimum_font_size_prepare(id: i32, points: f64) -> i32 {
    if MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || id <= 0
        || !points.is_finite()
        || points < 0.0
        || entry(id).is_some()
    {
        return 0;
    }
    let setter: Bool =
        msg_send![class!(WKPreferences), instancesRespondToSelector: sel!(setMinimumFontSize:)];
    let getter: Bool =
        msg_send![class!(WKPreferences), instancesRespondToSelector: sel!(minimumFontSize)];
    if !setter.as_bool() || !getter.as_bool() {
        return -1;
    }
    PREPARED.with_borrow_mut(|policies| match policies.entry(id) {
        Entry::Vacant(slot) => {
            slot.insert(points);
            1
        }
        Entry::Occupied(_) => 0,
    })
}

#[no_mangle]
pub extern "C" fn sp_mac_minimum_font_size_cancel(id: i32) {
    PREPARED.with_borrow_mut(|policies| policies.remove(&id));
}

pub(super) unsafe fn apply_prepared(id: i32, config: *mut AnyObject) -> bool {
    let Some(points) = PREPARED.with_borrow_mut(|policies| policies.remove(&id)) else {
        return true;
    };
    let preferences: *mut AnyObject = msg_send![config, preferences];
    if preferences.is_null() {
        return false;
    }
    let _: () = msg_send![preferences, setMinimumFontSize: points];
    let actual: f64 = msg_send![preferences, minimumFontSize];
    actual == points
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::webview;
    use std::ptr::null;

    const TARGET: i32 = 791;
    const ZERO: i32 = 792;
    const DEFAULT: i32 = 793;
    const RETRIED: i32 = 794;
    let create = |id, width| {
        webview::sp_create_window(
            id,
            c"Sharpite minimum font size fixture".as_ptr(),
            width,
            200,
            c"about:blank".as_ptr(),
            null(),
            0,
            0,
            c"".as_ptr(),
            0,
        )
    };
    let read = |id| {
        let window = entry(id).expect("minimum font size fixture window");
        let config: *mut AnyObject = msg_send![window.view, configuration];
        let preferences: *mut AnyObject = msg_send![config, preferences];
        let size: f64 = msg_send![preferences, minimumFontSize];
        size
    };

    assert_eq!(sp_mac_minimum_font_size_prepare(0, 17.5), 0);
    for invalid in [-1.0, f64::NAN, f64::INFINITY, f64::NEG_INFINITY] {
        assert_eq!(sp_mac_minimum_font_size_prepare(TARGET, invalid), 0);
    }
    assert_eq!(sp_mac_minimum_font_size_prepare(TARGET, 17.5), 1);
    assert_eq!(sp_mac_minimum_font_size_prepare(TARGET, 14.0), 0);
    assert_eq!(sp_mac_minimum_font_size_prepare(ZERO, 0.0), 1);
    assert_eq!(sp_mac_minimum_font_size_prepare(RETRIED, 20.0), 1);
    assert_eq!(create(RETRIED, 0), 0);
    assert!(entry(RETRIED).is_none());
    assert_eq!(sp_mac_minimum_font_size_prepare(RETRIED, 15.0), 0);
    sp_mac_minimum_font_size_cancel(RETRIED);

    for id in [TARGET, ZERO, DEFAULT, RETRIED] {
        assert_eq!(create(id, 360), 1);
        assert_eq!(sp_mac_minimum_font_size_prepare(id, 20.0), 0);
        assert!(!PREPARED.with_borrow(|policies| policies.contains_key(&id)));
    }
    assert_eq!(read(TARGET), 17.5);
    assert_eq!(read(ZERO), 0.0);
    assert_eq!(read(DEFAULT), 0.0);
    assert_eq!(read(RETRIED), read(DEFAULT));
    for id in [TARGET, ZERO, DEFAULT, RETRIED] {
        webview::sp_close(id);
    }
    println!("PASS: macOS WKWebView minimum font size, fractional points, isolated default and failed-create cleanup");
}
