use super::*;
use std::{
    cell::{Cell, RefCell},
    collections::{HashMap, HashSet},
    ffi::{CStr, CString},
    ptr::{dangling_mut, null},
};

const POLICY_CONNECTED: &std::ffi::CStr = c"sharpite-download-policy";
const DOWNLOADS_BLOCKED: &std::ffi::CStr = c"sharpite-downloads-blocked";
const HOST_POLICY: &std::ffi::CStr = c"sharpite-host-download-policy";
const DOWNLOAD_STATE: &std::ffi::CStr = c"sharpite-host-download-state";
type Callback =
    unsafe extern "C" fn(i64, i32, i32, *const c_char, *const c_char, *mut u8, i32) -> i32;
#[derive(Clone, Copy)]
pub(super) struct Policy {
    id: i32,
    ticket: i64,
    callback: Callback,
}

thread_local! {
    static BLOCKED: RefCell<HashSet<i32>> = RefCell::new(HashSet::new());
    static HOST: RefCell<HashMap<i32, Policy>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_browser_download_prepare(
    id: i32,
    ticket: i64,
    callback: Option<Callback>,
) -> i32 {
    let Some(callback) = callback else { return 0 };
    if CHROMIUM != 0 || id <= 0 || ticket <= 0 || !lookup(id).is_null() {
        return 0;
    }
    HOST.with_borrow_mut(|map| {
        if map.contains_key(&id) {
            0
        } else {
            map.insert(
                id,
                Policy {
                    id,
                    ticket,
                    callback,
                },
            );
            1
        }
    })
}
#[no_mangle]
pub extern "C" fn sp_browser_download_cancel(id: i32) {
    HOST.with_borrow_mut(|map| {
        map.remove(&id);
    });
}
pub(super) fn take_host(id: i32) -> Option<Policy> {
    HOST.with_borrow_mut(|map| map.remove(&id))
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
    if !connect(context) {
        return false;
    }
    g_object_set_data(view.cast(), DOWNLOADS_BLOCKED.as_ptr(), dangling_mut());
    true
}

unsafe fn connect(context: *mut WebKitWebContext) -> bool {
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
    true
}

unsafe extern "C" fn free_policy(data: gpointer) {
    drop(Box::from_raw(data.cast::<Policy>()));
}
unsafe extern "C" fn free_download(data: gpointer) {
    drop(Box::from_raw(data.cast::<DownloadState>()));
}

pub(super) unsafe fn host_for_view(
    context: *mut WebKitWebContext,
    view: *mut WebKitWebView,
    policy: Policy,
) -> bool {
    if !connect(context) {
        return false;
    }
    g_object_set_data_full(
        view.cast(),
        HOST_POLICY.as_ptr(),
        Box::into_raw(Box::new(policy)).cast(),
        Some(free_policy),
    );
    true
}

struct DownloadState {
    policy: Policy,
    view: *mut WebKitWebView,
    url: CString,
    destination: RefCell<Option<CString>>,
    failed: Cell<bool>,
}
struct DownloadRef(*mut WebKitDownload);
impl Drop for DownloadRef {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.0.cast()) }
    }
}
unsafe fn live(state: &DownloadState) -> bool {
    let window = lookup(state.policy.id);
    !window.is_null() && (*window).view == state.view
}

unsafe extern "C" fn download_started(
    _: *mut WebKitWebContext,
    download: *mut WebKitDownload,
    _: gpointer,
) {
    let view = webkit_download_get_web_view(download);
    if !view.is_null() && !g_object_get_data(view.cast(), DOWNLOADS_BLOCKED.as_ptr()).is_null() {
        webkit_download_cancel(download);
        return;
    }
    if view.is_null() {
        return;
    }
    let policy = g_object_get_data(view.cast(), HOST_POLICY.as_ptr()).cast::<Policy>();
    if policy.is_null() {
        return;
    }
    let request = webkit_download_get_request(download);
    let url = if request.is_null() {
        null()
    } else {
        webkit_uri_request_get_uri(request)
    };
    let url = if url.is_null() {
        CString::default()
    } else {
        CStr::from_ptr(url).to_owned()
    };
    let state = Box::into_raw(Box::new(DownloadState {
        policy: *policy,
        view,
        url,
        destination: RefCell::new(None),
        failed: Cell::new(false),
    }));
    g_object_set_data_full(
        download.cast(),
        DOWNLOAD_STATE.as_ptr(),
        state.cast(),
        Some(free_download),
    );
    for (name, callback) in [
        (c"decide-destination", decide as *const ()),
        (c"failed", failed as *const ()),
        (c"finished", finished as *const ()),
    ] {
        let callback = std::mem::transmute::<*const (), unsafe extern "C" fn()>(callback);
        if g_signal_connect_data(
            download.cast(),
            name.as_ptr(),
            Some(callback),
            state.cast(),
            None,
            0,
        ) == 0
        {
            webkit_download_cancel(download);
            return;
        }
    }
}

unsafe extern "C" fn decide(
    download: *mut WebKitDownload,
    suggested: *const c_char,
    data: gpointer,
) -> gboolean {
    g_object_ref(download.cast());
    let _hold = DownloadRef(download);
    let state = &*data.cast::<DownloadState>();
    if !live(state) {
        webkit_download_cancel(download);
        return 1;
    }
    let mut buffer = vec![0u8; 32768];
    let suggested = if suggested.is_null() {
        c"".as_ptr()
    } else {
        suggested
    };
    if (state.policy.callback)(
        state.policy.ticket,
        1,
        0,
        state.url.as_ptr(),
        suggested,
        buffer.as_mut_ptr(),
        buffer.len() as i32,
    ) == 0
        || !live(state)
    {
        webkit_download_cancel(download);
        return 1;
    }
    let Ok(path) = CStr::from_bytes_until_nul(&buffer) else {
        webkit_download_cancel(download);
        return 1;
    };
    let uri = g_filename_to_uri(path.as_ptr(), null(), null_mut());
    if uri.is_null() {
        webkit_download_cancel(download);
        return 1;
    }
    *state.destination.borrow_mut() = Some(path.to_owned());
    webkit_download_set_allow_overwrite(download, 0);
    webkit_download_set_destination(download, uri);
    g_free(uri.cast());
    1
}

unsafe extern "C" fn failed(_: *mut WebKitDownload, _: *mut GError, data: gpointer) {
    (&*data.cast::<DownloadState>()).failed.set(true);
}
unsafe extern "C" fn finished(download: *mut WebKitDownload, data: gpointer) {
    g_object_ref(download.cast());
    let _hold = DownloadRef(download);
    let state = &*data.cast::<DownloadState>();
    if !live(state) {
        return;
    }
    let destination = state.destination.borrow_mut().take();
    if let Some(destination) = destination {
        (state.policy.callback)(
            state.policy.ticket,
            2,
            i32::from(!state.failed.get()),
            state.url.as_ptr(),
            destination.as_ptr(),
            null_mut(),
            0,
        );
    }
}
