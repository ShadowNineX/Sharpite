use super::*;
use objc2::{class, msg_send, runtime::Bool};
use objc2_foundation::NSString;

thread_local! {
    static BASE_ICON: Cell<*mut AnyObject> = const { Cell::new(null_mut()) };
    static CAPTURED: Cell<bool> = const { Cell::new(false) };
}

#[no_mangle]
pub unsafe extern "C" fn sp_runtime_app_icon_file(path: *const c_char) -> i32 {
    if QUITTING.load(Ordering::Acquire) || !is_initialized() {
        return 0;
    }
    if path.is_null() {
        restore();
        return 1;
    }
    let file: *mut AnyObject = msg_send![class!(NSString), stringWithUTF8String:path];
    if file.is_null() {
        return 0;
    }
    let absolute: Bool = msg_send![file, isAbsolutePath];
    if !absolute.as_bool() {
        return 0;
    }
    let ext: *mut AnyObject = msg_send![file, pathExtension];
    let comparison: isize = msg_send![ext, caseInsensitiveCompare:&*NSString::from_str("png")];
    if comparison != 0 {
        return 0;
    }
    let icon: *mut AnyObject = msg_send![class!(NSImage), alloc];
    let icon: *mut AnyObject = msg_send![icon, initWithContentsOfFile:file];
    if icon.is_null() {
        return 0;
    }
    let valid: Bool = msg_send![icon, isValid];
    if !valid.as_bool() {
        let _: () = msg_send![icon, release];
        return 0;
    }
    let app = app::application();
    if !CAPTURED.get() {
        let initial: *mut AnyObject = msg_send![app, applicationIconImage];
        if !initial.is_null() {
            let _: *mut AnyObject = msg_send![initial, retain];
        }
        BASE_ICON.set(initial);
        CAPTURED.set(true);
    }
    let _: () = msg_send![app, setApplicationIconImage:icon];
    let _: () = msg_send![icon, release];
    1
}

unsafe fn restore() {
    if !CAPTURED.replace(false) {
        return;
    }
    let initial = BASE_ICON.replace(null_mut());
    let _: () = msg_send![app::application(), setApplicationIconImage:initial];
    if !initial.is_null() {
        let _: () = msg_send![initial, release];
    }
}

pub(super) unsafe fn cleanup() {
    restore();
}
