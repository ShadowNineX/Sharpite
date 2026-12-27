use super::*;
use objc2::{class, msg_send, runtime::Bool};
use objc2_foundation::NSString;

thread_local! {
    static STARTUP_ICON: Cell<*mut AnyObject> = const { Cell::new(null_mut()) };
    static REPLACED: Cell<bool> = const { Cell::new(false) };
}

pub(super) unsafe fn set_startup(icon: *mut AnyObject) {
    let _: *mut AnyObject = msg_send![icon, retain];
    let previous = STARTUP_ICON.replace(icon);
    let _: () = msg_send![app::application(), setApplicationIconImage:icon];
    if !previous.is_null() {
        let _: () = msg_send![previous, release];
    }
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
    REPLACED.set(true);
    let _: () = msg_send![app::application(), setApplicationIconImage:icon];
    let _: () = msg_send![icon, release];
    1
}

unsafe fn restore() {
    if REPLACED.replace(false) {
        // A nil override lets AppKit restore the bundle's own icon or its fallback.
        let _: () = msg_send![app::application(), setApplicationIconImage:STARTUP_ICON.get()];
    }
}

pub(super) unsafe fn cleanup() {
    restore();
    let startup = STARTUP_ICON.replace(null_mut());
    if !startup.is_null() {
        let _: () = msg_send![startup, release];
    }
}
