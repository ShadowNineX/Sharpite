use super::*;
use std::{cell::RefCell, collections::HashSet, ptr::dangling_mut};

const POLICY_CONNECTED: &std::ffi::CStr = c"sharpite-download-policy";
const DOWNLOADS_BLOCKED: &std::ffi::CStr = c"sharpite-downloads-blocked";

thread_local! {
    static BLOCKED: RefCell<HashSet<i32>> = RefCell::new(HashSet::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_linux_block_downloads_prepare(id: i32) -> i32 {
    if CHROMIUM != 0 || id <= 0 || !lookup(id).is_null() {
        return 0;
    }
    BLOCKED.with_borrow_mut(|blocked| blocked.insert(id) as i32)
}

#[no_mangle]
pub extern "C" fn sp_linux_block_downloads_cancel(id: i32) {
    BLOCKED.with_borrow_mut(|blocked| {
        blocked.remove(&id);
    });
}

pub(super) fn take_blocked(id: i32) -> bool {
    BLOCKED.with_borrow_mut(|blocked| blocked.remove(&id))
}

pub(super) unsafe fn block_for_view(
    context: *mut WebKitWebContext,
    view: *mut WebKitWebView,
) -> bool {
    if g_object_get_data(context.cast(), POLICY_CONNECTED.as_ptr()).is_null() {
        let callback =
            std::mem::transmute::<*const (), unsafe extern "C" fn()>(download_started as *const ());
        let signal = g_signal_connect_data(
            context.cast(),
            c"download-started".as_ptr(),
            Some(callback),
            null_mut(),
            None,
            0,
        );
        if signal == 0 {
            return false;
        }
        g_object_set_data(context.cast(), POLICY_CONNECTED.as_ptr(), dangling_mut());
    }
    // The WebKit context is shared. Keep the opt-out on the originating view.
    g_object_set_data(view.cast(), DOWNLOADS_BLOCKED.as_ptr(), dangling_mut());
    true
}

unsafe extern "C" fn download_started(
    _: *mut WebKitWebContext,
    download: *mut WebKitDownload,
    _: gpointer,
) {
    let view = webkit_download_get_web_view(download);
    if !view.is_null() && !g_object_get_data(view.cast(), DOWNLOADS_BLOCKED.as_ptr()).is_null() {
        webkit_download_cancel(download);
    }
}
