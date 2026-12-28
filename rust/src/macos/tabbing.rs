//! AppKit window tabbing configured before a window is first displayed.
use super::{entry, is_initialized, is_quitting};
use objc2::{runtime::AnyObject, MainThreadMarker};
use objc2_app_kit::{NSWindow, NSWindowTabbingMode};
use objc2_foundation::NSString;
use std::{
    cell::RefCell,
    collections::{hash_map::Entry, HashMap},
    ffi::{c_char, CStr},
};

struct Policy {
    mode: NSWindowTabbingMode,
    identifier: Option<String>,
}

thread_local! {
    static PREPARED: RefCell<HashMap<i32, Policy>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_tabbing_prepare(
    id: i32,
    mode: i32,
    identifier: *const c_char,
) -> i32 {
    if MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || id <= 0
        || entry(id).is_some()
    {
        return 0;
    }
    let mode = match mode {
        0 => NSWindowTabbingMode::Automatic,
        1 => NSWindowTabbingMode::Preferred,
        2 => NSWindowTabbingMode::Disallowed,
        _ => return 0,
    };
    let identifier = if identifier.is_null() {
        None
    } else {
        let Ok(value) = CStr::from_ptr(identifier).to_str() else {
            return 0;
        };
        if value.trim().is_empty() {
            return 0;
        }
        Some(value.to_owned())
    };
    PREPARED.with_borrow_mut(|policies| match policies.entry(id) {
        Entry::Vacant(slot) => {
            slot.insert(Policy { mode, identifier });
            1
        }
        Entry::Occupied(_) => 0,
    })
}

#[no_mangle]
pub extern "C" fn sp_mac_tabbing_cancel(id: i32) {
    PREPARED.with_borrow_mut(|policies| {
        policies.remove(&id);
    });
}

pub(super) unsafe fn apply(id: i32, window: *mut AnyObject, allows_tabs: bool) -> bool {
    let Some(policy) = PREPARED.with_borrow_mut(|policies| policies.remove(&id)) else {
        return true;
    };
    if !allows_tabs && policy.mode != NSWindowTabbingMode::Disallowed {
        return false;
    }
    let window = &*window.cast::<NSWindow>();
    if let Some(identifier) = policy.identifier {
        let identifier = NSString::from_str(&identifier);
        window.setTabbingIdentifier(&identifier);
        if !window.tabbingIdentifier().isEqualToString(&identifier) {
            return false;
        }
    }
    window.setTabbingMode(policy.mode);
    window.tabbingMode() == policy.mode
}
