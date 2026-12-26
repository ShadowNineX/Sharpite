//! LocalAuthentication request ownership and thread-safe asynchronous completion.
use block2::RcBlock;
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
};
use objc2_foundation::NSString;
use std::{
    ffi::{c_char, c_void, CStr},
    ptr,
    sync::{
        atomic::{AtomicI32, Ordering},
        Arc,
    },
};
#[link(name = "LocalAuthentication", kind = "framework")]
extern "C" {
    static LAErrorDomain: *mut AnyObject;
}
struct Request {
    context: *mut AnyObject,
    result: Arc<AtomicI32>,
}
unsafe fn domain_code(error: *mut AnyObject) -> Option<isize> {
    if error.is_null() {
        return None;
    }
    let domain: *mut AnyObject = msg_send![error, domain];
    let matches: Bool = msg_send![domain, isEqualToString: LAErrorDomain];
    if matches.as_bool() {
        Some(msg_send![error, code])
    } else {
        None
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_mac_auth_status(credentials: i32, touch_id: *mut i32) -> i32 {
    if touch_id.is_null() {
        return 1;
    }
    let context: *mut AnyObject = msg_send![class!(LAContext), new];
    let mut error: *mut AnyObject = ptr::null_mut();
    let policy: isize = if credentials != 0 { 2 } else { 1 };
    let ok: Bool = msg_send![context, canEvaluatePolicy: policy, error: &mut error];
    let biometry: isize = msg_send![context, biometryType];
    *touch_id = i32::from(biometry == 1);
    let result = if ok.as_bool() {
        0
    } else {
        match domain_code(error) {
            Some(-7) => 2,
            Some(-8) => 3,
            Some(-5) => 4,
            _ => 1,
        }
    };
    let _: () = msg_send![context, release];
    result
}
#[no_mangle]
pub unsafe extern "C" fn sp_mac_auth_start(
    credentials: i32,
    reason: *const c_char,
    cancel_title: *const c_char,
) -> *mut c_void {
    let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
    let active: Bool = msg_send![app, isActive];
    if !active.as_bool() || reason.is_null() || *reason == 0 {
        return ptr::null_mut();
    }
    let Ok(reason) = CStr::from_ptr(reason).to_str() else {
        return ptr::null_mut();
    };
    let reason = NSString::from_str(reason);
    let context: *mut AnyObject = msg_send![class!(LAContext), new];
    let policy: isize = if credentials != 0 { 2 } else { 1 };
    let ok: Bool =
        msg_send![context, canEvaluatePolicy: policy, error: ptr::null_mut::<*mut AnyObject>()];
    if !ok.as_bool() {
        let _: () = msg_send![context, release];
        return ptr::null_mut();
    }
    if !cancel_title.is_null() && *cancel_title != 0 {
        if let Ok(title) = CStr::from_ptr(cancel_title).to_str() {
            let title = NSString::from_str(title);
            let _: () = msg_send![context, setLocalizedCancelTitle: &*title];
        }
    }
    if credentials == 0 {
        let empty = NSString::from_str("");
        let _: () = msg_send![context, setLocalizedFallbackTitle: &*empty];
    }
    let result = Arc::new(AtomicI32::new(0));
    let callback_result = result.clone();
    let callback = RcBlock::new(move |success: Bool, error: *mut AnyObject| {
        let value = if success.as_bool() {
            1
        } else {
            match unsafe { domain_code(error) } {
                Some(-2 | -3 | -4 | -9) => 2,
                Some(-1) => 3,
                _ => 4,
            }
        };
        callback_result.store(value, Ordering::Release);
    });
    let _: () =
        msg_send![context, evaluatePolicy: policy, localizedReason: &*reason, reply: &*callback];
    Box::into_raw(Box::new(Request { context, result })).cast()
}
#[no_mangle]
pub unsafe extern "C" fn sp_mac_auth_result(request: *mut c_void) -> i32 {
    if request.is_null() {
        return 0;
    }
    (*(request.cast::<Request>()))
        .result
        .load(Ordering::Acquire)
}
#[no_mangle]
pub unsafe extern "C" fn sp_mac_auth_release(request: *mut c_void) {
    if request.is_null() {
        return;
    }
    let request = Box::from_raw(request.cast::<Request>());
    let _: () = msg_send![request.context, invalidate];
    let _: () = msg_send![request.context, release];
}
