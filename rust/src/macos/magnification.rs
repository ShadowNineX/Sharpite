//! Per-window opt-in for WKWebView magnification gestures.
use super::webview_gestures::{self, Gesture};

#[no_mangle]
pub unsafe extern "C" fn sp_mac_magnification_prepare(id: i32, allowed: i32) -> i32 {
    webview_gestures::prepare(id, Gesture::Magnification, allowed)
}

#[no_mangle]
pub extern "C" fn sp_mac_magnification_cancel(id: i32) {
    webview_gestures::cancel(id, Gesture::Magnification);
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::{entry, webview};
    use objc2::{msg_send, runtime::Bool};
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
        assert!(!webview_gestures::is_prepared(id, Gesture::Magnification));
    }
    for id in [ENABLED, DISABLED, DEFAULT] {
        webview::sp_close(id);
    }
    println!("PASS: macOS WKWebView magnification startup, explicit settings and isolated native default");
}
