//! Per-window opt-in for WKWebView back and forward navigation gestures.
use super::webview_gestures::{self, Gesture};

#[no_mangle]
pub unsafe extern "C" fn sp_window_mac_swipe_navigation_prepare(id: i32, allowed: i32) -> i32 {
    webview_gestures::prepare(id, Gesture::SwipeNavigation, allowed)
}

#[no_mangle]
pub extern "C" fn sp_window_mac_swipe_navigation_cancel(id: i32) {
    webview_gestures::cancel(id, Gesture::SwipeNavigation);
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::{entry, magnification, webview};
    use objc2::{msg_send, runtime::Bool};
    use std::ptr::null;

    const DEFAULT: i32 = 781;
    const ENABLED: i32 = 782;
    const DISABLED: i32 = 783;
    const RETRIED: i32 = 784;
    let create = |id, width| {
        webview::sp_create_window(
            id,
            c"Sharpite swipe navigation fixture".as_ptr(),
            width,
            180,
            c"about:blank".as_ptr(),
            null(),
            0,
            0,
            c"".as_ptr(),
            0,
        )
    };
    let swipe_allowed = |id| {
        let window = entry(id).expect("swipe navigation fixture window");
        let actual: Bool = msg_send![window.view, allowsBackForwardNavigationGestures];
        actual.as_bool()
    };

    assert_eq!(sp_window_mac_swipe_navigation_prepare(0, 1), 0);
    assert_eq!(sp_window_mac_swipe_navigation_prepare(ENABLED, 2), 0);
    assert_eq!(sp_window_mac_swipe_navigation_prepare(ENABLED, 1), 1);
    assert_eq!(sp_window_mac_swipe_navigation_prepare(ENABLED, 0), 0);
    assert_eq!(sp_window_mac_swipe_navigation_prepare(DISABLED, 0), 1);
    assert_eq!(magnification::sp_mac_magnification_prepare(DISABLED, 1), 1);
    assert_eq!(sp_window_mac_swipe_navigation_prepare(RETRIED, 1), 1);
    assert_eq!(create(RETRIED, 0), 0);
    assert!(entry(RETRIED).is_none());
    assert!(webview_gestures::is_prepared(
        RETRIED,
        Gesture::SwipeNavigation
    ));
    sp_window_mac_swipe_navigation_cancel(RETRIED);
    assert!(!webview_gestures::is_prepared(
        RETRIED,
        Gesture::SwipeNavigation
    ));

    for id in [DEFAULT, ENABLED, DISABLED, RETRIED] {
        assert_eq!(create(id, 300), 1);
        assert_eq!(sp_window_mac_swipe_navigation_prepare(id, 1), 0);
        assert!(!webview_gestures::is_prepared(id, Gesture::SwipeNavigation));
    }
    assert!(swipe_allowed(ENABLED));
    assert!(!swipe_allowed(DISABLED));
    assert_eq!(swipe_allowed(RETRIED), swipe_allowed(DEFAULT));
    assert!(!swipe_allowed(DEFAULT));
    let window = entry(DISABLED).expect("combined gesture fixture window");
    let magnification: Bool = msg_send![window.view, allowsMagnification];
    assert!(magnification.as_bool());
    drop(window);

    for id in [DEFAULT, ENABLED, DISABLED, RETRIED] {
        webview::sp_close(id);
    }
    println!("PASS: macOS WKWebView swipe navigation startup, isolated native default and failed-create cleanup");
}
