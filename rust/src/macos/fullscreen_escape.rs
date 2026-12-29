//! Per-window handling of the AppKit cancel command in a native full-screen Space.
use super::{entry, is_initialized, is_quitting, owner};
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Sel},
    MainThreadMarker,
};
use objc2_app_kit::NSWindowStyleMask;
use std::{cell::RefCell, collections::HashSet};

#[cfg(feature = "native-probes")]
#[path = "fullscreen_escape_probe.rs"]
mod probe;
#[cfg(feature = "native-probes")]
pub(super) use probe::run as run_probe;

thread_local! {
    static PREPARED: RefCell<HashSet<i32>> = RefCell::new(HashSet::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_fullscreen_escape_prepare(id: i32) -> i32 {
    if id <= 0
        || MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || entry(id).is_some()
    {
        return 0;
    }
    PREPARED.with_borrow_mut(|ids| i32::from(ids.insert(id)))
}

#[no_mangle]
pub extern "C" fn sp_mac_fullscreen_escape_cancel(id: i32) {
    take_prepared(id);
}

pub(super) fn take_prepared(id: i32) -> bool {
    PREPARED.with_borrow_mut(|ids| ids.remove(&id))
}

unsafe fn native_fullscreen(window: *mut AnyObject) -> bool {
    let style: NSWindowStyleMask = msg_send![window, styleMask];
    style.contains(NSWindowStyleMask::FullScreen)
}

pub(super) unsafe extern "C-unwind" fn cancel_operation(
    window: *mut AnyObject,
    _: Sel,
    sender: *mut AnyObject,
) {
    // Let WebKit and the responder chain process the key before handling the
    // fallback cancel command on the NSWindow.
    if owner(window).is_some_and(|entry| entry.prevent_fullscreen_escape)
        && native_fullscreen(window)
    {
        return;
    }
    let _: () = msg_send![super(window, class!(NSWindow)), cancelOperation: sender];
}
