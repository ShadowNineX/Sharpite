//! WKDownload support for windows that explicitly route downloads through C#.
use super::{delegate, download_policy, entry, is_quitting, owner};
use block2::DynBlock;
use objc2::{
    class, msg_send,
    rc::Retained,
    runtime::{AnyClass, AnyObject, AnyProtocol, ClassBuilder, Sel},
    sel,
};
use objc2_foundation::NSString;
use std::{
    cell::RefCell,
    collections::HashMap,
    ffi::{c_char, CStr, CString},
    path::Path,
    ptr::null_mut,
    rc::Rc,
    sync::OnceLock,
};

type Obj = *mut AnyObject;
type Callback =
    unsafe extern "C" fn(i64, i32, i32, *const c_char, *const c_char, *mut u8, i32) -> i32;

pub(super) struct State {
    ticket: i64,
    callback: Callback,
    active: RefCell<HashMap<Obj, Download>>,
}

struct Download {
    object: Retained<AnyObject>,
    transfer: Option<(CString, CString)>,
}

thread_local! {
    static PREPARED: RefCell<HashMap<i32, State>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_browser_download_prepare(
    id: i32,
    ticket: i64,
    callback: Option<Callback>,
) -> i32 {
    let Some(callback) = callback else { return 0 };
    if id <= 0 || ticket <= 0 || entry(id).is_some() || !download_policy::supported() {
        return 0;
    }
    PREPARED.with_borrow_mut(|pending| {
        let std::collections::hash_map::Entry::Vacant(slot) = pending.entry(id) else {
            return 0;
        };
        slot.insert(State {
            ticket,
            callback,
            active: RefCell::new(HashMap::new()),
        });
        1
    })
}

#[no_mangle]
pub extern "C" fn sp_browser_download_cancel(id: i32) {
    take(id);
}

pub(super) fn take(id: i32) -> Option<State> {
    PREPARED.with_borrow_mut(|pending| pending.remove(&id))
}

impl State {
    pub(super) unsafe fn close(&self) {
        let active = std::mem::take(&mut *self.active.borrow_mut());
        for download in active.into_values() {
            let object = Retained::as_ptr(&download.object).cast_mut();
            let _: () = msg_send![object, setDelegate: null_mut::<AnyObject>()];
            download_policy::cancel(object);
        }
    }
}

unsafe extern "C-unwind" fn response_policy(
    this: Obj,
    _: Sel,
    view: Obj,
    response: Obj,
    handler: &DynBlock<dyn Fn(isize)>,
) {
    let policy = owner(this)
        .filter(|w| !is_quitting() && w.view == view && w.browser_downloads.is_some())
        .and_then(|_| download_policy::displayable_response(response))
        .map_or(0, |displayable| if displayable { 1 } else { 2 });
    handler.call((policy,));
}

unsafe extern "C-unwind" fn begin(this: Obj, _: Sel, view: Obj, _: Obj, download: Obj) {
    let window = owner(this).filter(|w| !is_quitting() && w.view == view);
    let Some(state) = window.as_ref().and_then(|w| w.browser_downloads.as_ref()) else {
        download_policy::cancel(download);
        return;
    };
    let Some(object) = Retained::retain(download) else {
        return;
    };
    state.active.borrow_mut().insert(
        download,
        Download {
            object,
            transfer: None,
        },
    );
    let _: () = msg_send![download, setDelegate: this];
}

unsafe extern "C-unwind" fn destination(
    this: Obj,
    _: Sel,
    download: Obj,
    response: Obj,
    suggested: Obj,
    handler: &DynBlock<dyn Fn(Obj)>,
) {
    let Some(window) = owner(this).filter(|_| !is_quitting()) else {
        handler.call((null_mut(),));
        return;
    };
    let Some(state) = &window.browser_downloads else {
        handler.call((null_mut(),));
        return;
    };
    let selected = (|| {
        if !state.active.borrow().contains_key(&download) {
            return None;
        }
        let source = delegate::text(delegate::url(response));
        let name = delegate::text(suggested);
        if source.is_null() || name.is_null() {
            return None;
        }
        let source = CStr::from_ptr(source).to_owned();
        let mut buffer = vec![0u8; 32768];
        if (state.callback)(
            state.ticket,
            1,
            0,
            source.as_ptr(),
            name,
            buffer.as_mut_ptr(),
            buffer.len() as i32,
        ) == 0
            || is_quitting()
            || entry(window.id).is_none_or(|current| !Rc::ptr_eq(&current, &window))
        {
            return None;
        }
        let destination = CStr::from_bytes_until_nul(&buffer).ok()?;
        let path = destination.to_str().ok()?;
        if !Path::new(path).is_absolute() {
            return None;
        }
        let path = NSString::from_str(path);
        let url: Obj = msg_send![class!(NSURL), fileURLWithPath: &*path];
        if url.is_null() {
            return None;
        }
        let mut active = state.active.borrow_mut();
        let record = active.get_mut(&download)?;
        record.transfer = Some((source, destination.to_owned()));
        Some(url)
    })();
    let discarded = if selected.is_none() {
        state.active.borrow_mut().remove(&download)
    } else {
        None
    };
    if discarded.is_some() {
        let _: () = msg_send![download, setDelegate: null_mut::<AnyObject>()];
    }
    handler.call((selected.unwrap_or_else(null_mut),));
    drop(discarded);
}

unsafe fn complete(this: Obj, download: Obj, succeeded: bool) {
    let Some(window) = owner(this).filter(|_| !is_quitting()) else {
        return;
    };
    let Some(state) = &window.browser_downloads else {
        return;
    };
    let record = state.active.borrow_mut().remove(&download);
    if let Some(record) = record {
        let _: () = msg_send![download, setDelegate: null_mut::<AnyObject>()];
        if let Some((source, destination)) = record.transfer {
            (state.callback)(
                state.ticket,
                2,
                i32::from(succeeded),
                source.as_ptr(),
                destination.as_ptr(),
                null_mut(),
                0,
            );
        }
    }
}

unsafe extern "C-unwind" fn finished(this: Obj, _: Sel, download: Obj) {
    complete(this, download, true);
}

unsafe extern "C-unwind" fn failed(this: Obj, _: Sel, download: Obj, _: Obj, _: Obj) {
    complete(this, download, false);
}

pub(super) unsafe fn delegate_class() -> &'static AnyClass {
    static CLASS: OnceLock<&AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut class = ClassBuilder::new(
            c"SharpiteBrowserDownloadDelegate",
            delegate::delegate_class(),
        )
        .unwrap();
        if let Some(protocol) = AnyProtocol::get(c"WKDownloadDelegate") {
            class.add_protocol(protocol);
        }
        class.add_method(
            sel!(webView:decidePolicyForNavigationResponse:decisionHandler:),
            response_policy as unsafe extern "C-unwind" fn(_, _, _, _, _),
        );
        for selector in [
            sel!(webView:navigationAction:didBecomeDownload:),
            sel!(webView:navigationResponse:didBecomeDownload:),
        ] {
            class.add_method(
                selector,
                begin as unsafe extern "C-unwind" fn(_, _, _, _, _),
            );
        }
        class.add_method(
            sel!(download:decideDestinationUsingResponse:suggestedFilename:completionHandler:),
            destination as unsafe extern "C-unwind" fn(_, _, _, _, _, _),
        );
        class.add_method(
            sel!(downloadDidFinish:),
            finished as unsafe extern "C-unwind" fn(_, _, _),
        );
        class.add_method(
            sel!(download:didFailWithError:resumeData:),
            failed as unsafe extern "C-unwind" fn(_, _, _, _, _),
        );
        class.register()
    })
}
