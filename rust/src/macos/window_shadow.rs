//! Per-window shadow controls using AppKit's native shadow property.
use super::{entry, is_initialized, is_quitting};
use objc2::{runtime::AnyObject, MainThreadMarker};
use objc2_app_kit::NSWindow;
use std::{
    cell::RefCell,
    collections::{hash_map::Entry, HashMap},
};

thread_local! {
    static PREPARED: RefCell<HashMap<i32, bool>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_shadow_prepare(id: i32, enabled: i32) -> i32 {
    if MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || id <= 0
        || !matches!(enabled, 0 | 1)
        || entry(id).is_some()
    {
        return 0;
    }
    PREPARED.with_borrow_mut(|policies| match policies.entry(id) {
        Entry::Vacant(slot) => {
            slot.insert(enabled != 0);
            1
        }
        Entry::Occupied(_) => 0,
    })
}

#[no_mangle]
pub extern "C" fn sp_window_shadow_cancel(id: i32) {
    PREPARED.with_borrow_mut(|policies| {
        policies.remove(&id);
    });
}

pub(super) unsafe fn apply_prepared(id: i32, window: *mut AnyObject, notch: bool) -> bool {
    let Some(enabled) = PREPARED.with_borrow_mut(|policies| policies.remove(&id)) else {
        return true;
    };
    !notch && apply(&*window.cast::<NSWindow>(), enabled)
}

fn apply(window: &NSWindow, enabled: bool) -> bool {
    window.setHasShadow(enabled);
    window.hasShadow() == enabled
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_get_shadow(id: i32) -> i32 {
    if MainThreadMarker::new().is_none() || is_quitting() {
        return -1;
    }
    let Some(w) = entry(id).filter(|w| !w.notch) else {
        return -1;
    };
    let window = &*w.window.cast::<NSWindow>();
    i32::from(window.hasShadow())
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_set_shadow(id: i32, enabled: i32) -> i32 {
    if MainThreadMarker::new().is_none() || is_quitting() || !matches!(enabled, 0 | 1) {
        return 0;
    }
    let Some(w) = entry(id).filter(|w| !w.notch) else {
        return 0;
    };
    i32::from(apply(&*w.window.cast::<NSWindow>(), enabled != 0))
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::{notch, webview};
    use std::ptr::null;

    const ID: i32 = 737;
    const PEER: i32 = 738;
    const PANEL: i32 = 739;
    let create = |id, borderless| {
        webview::sp_create_window(
            id,
            c"Sharpite shadow fixture".as_ptr(),
            300,
            180,
            c"about:blank".as_ptr(),
            null(),
            0,
            borderless,
            c"".as_ptr(),
            0,
        )
    };
    assert_eq!(sp_window_shadow_prepare(ID, 2), 0);
    assert_eq!(sp_window_get_shadow(ID), -1);
    assert_eq!(sp_window_set_shadow(ID, 1), 0);
    assert_eq!(sp_window_shadow_prepare(ID, 0), 1);
    assert_eq!(sp_window_shadow_prepare(ID, 1), 0);
    assert_eq!(create(ID, 0), 1);
    assert_eq!(sp_window_get_shadow(ID), 0);
    assert_eq!(sp_window_shadow_prepare(ID, 1), 0);

    assert_eq!(sp_window_shadow_prepare(PEER, 1), 1);
    sp_window_shadow_cancel(PEER);
    assert_eq!(sp_window_shadow_prepare(PEER, 0), 1);
    sp_window_shadow_cancel(PEER);
    assert_eq!(create(PEER, 0), 1);
    assert_eq!(sp_window_get_shadow(PEER), 1);
    assert_eq!(sp_window_set_shadow(ID, 2), 0);
    assert_eq!(sp_window_get_shadow(ID), 0);
    assert_eq!(sp_window_set_shadow(ID, 1), 1);
    assert_eq!(sp_window_get_shadow(ID), 1);
    assert_eq!(sp_window_set_shadow(ID, 0), 1);
    assert_eq!(sp_window_get_shadow(ID), 0);
    assert_eq!(sp_window_get_shadow(PEER), 1);

    assert_eq!(notch::sp_notch_prepare(PANEL, 360, 92, 0, 0, 0.02), 1);
    assert_eq!(create(PANEL, 1), 1);
    let panel = entry(PANEL).expect("shadow fixture notch panel");
    let window = &*panel.window.cast::<NSWindow>();
    assert!(!window.hasShadow());
    assert_eq!(sp_window_get_shadow(PANEL), -1);
    assert_eq!(sp_window_set_shadow(PANEL, 1), 0);
    assert!(!window.hasShadow());
    webview::sp_close(PANEL);
    webview::sp_close(PEER);
    webview::sp_close(ID);
    assert_eq!(sp_window_get_shadow(ID), -1);
    assert_eq!(sp_window_set_shadow(ID, 1), 0);

    assert_eq!(sp_window_shadow_prepare(ID, 1), 1);
    assert_eq!(create(ID, 1), 1);
    assert_eq!(sp_window_get_shadow(ID), 1);
    assert_eq!(sp_window_set_shadow(ID, 0), 1);
    assert_eq!(sp_window_get_shadow(ID), 0);
    webview::sp_close(ID);
    println!(
        "PASS: AppKit shadow startup and runtime readback, window isolation and notch preservation"
    );
}
