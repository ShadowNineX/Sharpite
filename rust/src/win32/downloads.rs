//! Opt-in per-window browser download routing.
use super::*;
use std::ptr;

type Callback =
    unsafe extern "C" fn(i64, i32, i32, *const c_char, *const c_char, *mut u8, i32) -> i32;
#[derive(Clone, Copy)]
pub(super) struct Policy {
    ticket: i64,
    callback: Callback,
}

thread_local! { static PREPARED: RefCell<BTreeMap<i32, Policy>> = const { RefCell::new(BTreeMap::new()) }; }

#[no_mangle]
pub unsafe extern "C" fn sp_browser_download_prepare(
    id: i32,
    ticket: i64,
    callback: Option<Callback>,
) -> i32 {
    let Some(callback) = callback else { return 0 };
    if id <= 0 || ticket <= 0 || window(id).is_some() {
        return 0;
    }
    PREPARED.with_borrow_mut(|map| {
        if map.contains_key(&id) {
            0
        } else {
            map.insert(id, Policy { ticket, callback });
            1
        }
    })
}
#[no_mangle]
pub extern "C" fn sp_browser_download_cancel(id: i32) {
    PREPARED.with_borrow_mut(|map| {
        map.remove(&id);
    });
}
pub(super) fn take(id: i32) -> Option<Policy> {
    PREPARED.with_borrow_mut(|map| map.remove(&id))
}

pub(super) unsafe fn start(
    w: &Rc<Window>,
    args: &ICoreWebView2DownloadStartingEventArgs,
) -> Result<()> {
    // Setting Cancel is irreversible on some runtimes. Cancel only on failure.
    if start_inner(w, args).is_err() {
        args.SetCancel(true)
    } else {
        Ok(())
    }
}

unsafe fn start_inner(w: &Rc<Window>, args: &ICoreWebView2DownloadStartingEventArgs) -> Result<()> {
    let Some(policy) = w.download_policy else {
        return args.SetCancel(true);
    };
    let operation = args.DownloadOperation()?;
    let source = string(|p| operation.Uri(p))?;
    let suggested = string(|p| args.ResultFilePath(p))?;
    let (Ok(source), Ok(suggested)) = (CString::new(source), CString::new(suggested)) else {
        return args.SetCancel(true);
    };
    let mut buffer = vec![0u8; 32768];
    if (policy.callback)(
        policy.ticket,
        1,
        0,
        source.as_ptr(),
        suggested.as_ptr(),
        buffer.as_mut_ptr(),
        buffer.len() as i32,
    ) == 0
        || !w.active()
    {
        return args.SetCancel(true);
    }
    let Ok(destination) = CStr::from_bytes_until_nul(&buffer) else {
        return args.SetCancel(true);
    };
    let Ok(path) = destination.to_str() else {
        return args.SetCancel(true);
    };
    let destination = CString::new(path).map_err(|_| E_INVALIDARG)?;
    let weak = Rc::downgrade(w);
    let token = Rc::new(Cell::new(0i64));
    let token_callback = token.clone();
    let callback = wv::StateChangedEventHandler::create(Box::new(move |sender, _| {
        let Some(sender) = sender else { return Ok(()) };
        let mut state = COREWEBVIEW2_DOWNLOAD_STATE::default();
        sender.State(&mut state)?;
        if state != COREWEBVIEW2_DOWNLOAD_STATE_IN_PROGRESS {
            let _ = sender.remove_StateChanged(token_callback.get());
            if weak.upgrade().is_some_and(|w| w.active()) {
                (policy.callback)(
                    policy.ticket,
                    2,
                    i32::from(state == COREWEBVIEW2_DOWNLOAD_STATE_COMPLETED),
                    source.as_ptr(),
                    destination.as_ptr(),
                    ptr::null_mut(),
                    0,
                );
            }
        }
        Ok(())
    }));
    let mut registration = 0;
    if operation
        .add_StateChanged(&callback, &mut registration)
        .is_err()
    {
        return args.SetCancel(true);
    }
    token.set(registration);
    if args
        .SetResultFilePath(&HSTRING::from(path))
        .and_then(|_| args.SetHandled(true))
        .is_err()
    {
        let _ = operation.remove_StateChanged(registration);
        return args.SetCancel(true);
    }
    if !w.active() {
        return args.SetCancel(true);
    }
    Ok(())
}
