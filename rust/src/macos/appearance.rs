//! Read the effective AppKit appearance, including inherited appearance.
use super::{entry, is_quitting};
use objc2::{
    msg_send,
    runtime::{AnyObject, Bool},
    MainThreadMarker,
};
use objc2_foundation::{NSArray, NSString};

const UNAVAILABLE: i32 = -2;
const UNKNOWN: i32 = -1;

// The caller checks that the public effectiveAppearance selector is available.
pub(super) unsafe fn effective_color(owner: *mut AnyObject) -> Option<i32> {
    let appearance: *mut AnyObject = msg_send![owner, effectiveAppearance];
    if appearance.is_null() {
        return None;
    }
    let aqua = NSString::from_str("NSAppearanceNameAqua");
    let dark = NSString::from_str("NSAppearanceNameDarkAqua");
    let names = NSArray::from_slice(&[&*aqua, &*dark]);
    let matched: *mut NSString = msg_send![appearance, bestMatchFromAppearancesWithNames: &*names];
    let matched = matched.as_ref()?;
    let is_dark: Bool = msg_send![matched, isEqualToString: &*dark];
    Some(i32::from(is_dark.as_bool()))
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_window_effective_theme(id: i32) -> i32 {
    if MainThreadMarker::new().is_none() || is_quitting() || !objc2::available!(macos = 10.14) {
        return UNAVAILABLE;
    }
    let Some(window) = entry(id) else {
        return UNAVAILABLE;
    };
    effective_color(window.window).unwrap_or(UNKNOWN)
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::{app, webview, window};
    use crate::abi::{SP_THEME_DARK, SP_THEME_LIGHT, SP_THEME_SYSTEM, SP_TITLE_BAR_THEME};
    use std::ptr::null;

    const MAIN: i32 = 788;
    const PEER: i32 = 789;
    const FRAMELESS: i32 = 790;
    let system = app::sp_theme();
    let create = |id, borderless, theme| {
        webview::sp_create_window(
            id,
            c"Sharpite effective theme fixture".as_ptr(),
            300,
            180,
            c"about:blank".as_ptr(),
            null(),
            0,
            borderless,
            c"".as_ptr(),
            theme,
        )
    };
    let set = |theme| window::sp_extra(MAIN, SP_TITLE_BAR_THEME, theme, null());

    assert_eq!(sp_mac_window_effective_theme(MAIN), UNAVAILABLE);
    assert_eq!(create(MAIN, 0, SP_THEME_DARK), 1);
    assert_eq!(create(PEER, 0, SP_THEME_LIGHT), 1);
    assert_eq!(create(FRAMELESS, 1, SP_THEME_SYSTEM), 1);
    assert_eq!(sp_mac_window_effective_theme(MAIN), 1);
    assert_eq!(sp_mac_window_effective_theme(PEER), 0);
    assert_eq!(sp_mac_window_effective_theme(FRAMELESS), system);
    assert_eq!(app::sp_theme(), system);

    assert_eq!(set(SP_THEME_LIGHT), 1);
    assert_eq!(sp_mac_window_effective_theme(MAIN), 0);
    assert_eq!(set(SP_THEME_DARK), 1);
    assert_eq!(sp_mac_window_effective_theme(MAIN), 1);
    assert_eq!(set(SP_THEME_SYSTEM), 1);
    assert_eq!(sp_mac_window_effective_theme(MAIN), app::sp_theme());
    assert_eq!(sp_mac_window_effective_theme(PEER), 0);
    assert_eq!(sp_mac_window_effective_theme(FRAMELESS), system);
    assert_eq!(app::sp_theme(), system);

    for id in [MAIN, PEER, FRAMELESS] {
        webview::sp_close(id);
        assert_eq!(sp_mac_window_effective_theme(id), UNAVAILABLE);
    }
    println!("PASS: macOS effective window theme, AppKit startup, live overrides, inheritance and peer isolation");
}
