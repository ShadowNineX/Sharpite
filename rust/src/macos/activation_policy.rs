//! Activation policy of the Sharpite AppKit process.
use super::{is_initialized, is_quitting, WINDOWS};
use objc2::MainThreadMarker;
use objc2_app_kit::{NSApplication, NSApplicationActivationPolicy as Policy};
use std::cell::Cell;

thread_local! {
    static PROHIBITED: Cell<bool> = const { Cell::new(false) };
}

pub(super) fn from_raw(policy: i32) -> Option<Policy> {
    match policy {
        0 => Some(Policy::Regular),
        1 => Some(Policy::Accessory),
        2 => Some(Policy::Prohibited),
        _ => None,
    }
}

pub(super) fn apply(app: &NSApplication, policy: Policy) -> bool {
    if app.activationPolicy() != policy
        && (!app.setActivationPolicy(policy) || app.activationPolicy() != policy)
    {
        return false;
    }
    PROHIBITED.set(policy == Policy::Prohibited);
    true
}

pub(super) fn permits_windows() -> bool {
    !PROHIBITED.get()
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_get_activation_policy() -> i32 {
    let Some(mtm) = MainThreadMarker::new() else {
        return -1;
    };
    if !is_initialized() || is_quitting() {
        return -1;
    }
    NSApplication::sharedApplication(mtm).activationPolicy().0 as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_set_activation_policy(policy: i32) -> i32 {
    let Some(mtm) = MainThreadMarker::new() else {
        return 0;
    };
    let Some(policy) = from_raw(policy) else {
        return 0;
    };
    if !is_initialized()
        || is_quitting()
        || (policy == Policy::Prohibited && WINDOWS.with_borrow(|windows| !windows.is_empty()))
    {
        return 0;
    }
    i32::from(apply(&NSApplication::sharedApplication(mtm), policy))
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe(startup: Policy) {
    use super::{app, entry, webview};
    use std::ptr::null;

    const ID: i32 = 755;
    let create = || {
        webview::sp_create_window(
            ID,
            c"Sharpite activation policy fixture".as_ptr(),
            300,
            180,
            c"about:blank".as_ptr(),
            null(),
            0,
            0,
            c"".as_ptr(),
            0,
        )
    };
    assert_eq!(sp_mac_get_activation_policy(), startup.0 as i32);
    if startup == Policy::Prohibited {
        assert_eq!(create(), 0);
        assert!(entry(ID).is_none());
    }

    assert_eq!(sp_mac_set_activation_policy(-1), 0);
    assert_eq!(sp_mac_get_activation_policy(), startup.0 as i32);
    assert_eq!(sp_mac_set_activation_policy(1), 1);
    assert_eq!(sp_mac_get_activation_policy(), 1);
    assert_eq!(create(), 1);
    assert_eq!(sp_mac_set_activation_policy(2), 0);
    assert_eq!(sp_mac_get_activation_policy(), 1);
    assert!(entry(ID).is_some());
    assert_eq!(sp_mac_set_activation_policy(0), 1);
    assert_eq!(sp_mac_get_activation_policy(), 0);
    assert!(entry(ID).is_some());
    webview::sp_close(ID);
    assert!(entry(ID).is_none());

    assert_eq!(sp_mac_set_activation_policy(2), 1);
    assert_eq!(sp_mac_get_activation_policy(), 2);
    assert_eq!(create(), 0);
    assert!(entry(ID).is_none());
    assert_eq!(sp_mac_set_activation_policy(0), 1);
    assert_eq!(sp_mac_get_activation_policy(), 0);
    assert_eq!(create(), 1);
    webview::sp_close(ID);
    app::sp_quit();
    println!(
        "PASS: macOS activation policy startup {}, runtime readback and window lifecycle",
        startup.0
    );
}
