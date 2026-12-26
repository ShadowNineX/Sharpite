//! Clipboard text and file-opening services. All entry points run on AppKit's UI thread.
use crate::abi::sp_reply_fn;
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
};
use objc2_foundation::NSString;
use std::ffi::{c_char, c_void, CStr};
use std::ptr;

#[link(name = "AppKit", kind = "framework")]
extern "C" {
    static NSPasteboardTypeString: *mut AnyObject;
    static NSPasteboardTypeHTML: *mut AnyObject;
}

unsafe fn string(value: *const c_char) -> Option<objc2::rc::Retained<NSString>> {
    if value.is_null() {
        return None;
    }
    CStr::from_ptr(value).to_str().ok().map(NSString::from_str)
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_read(ctx: *mut c_void, reply: sp_reply_fn) {
    let Some(reply) = reply else { return };
    let pasteboard: *mut AnyObject = msg_send![class!(NSPasteboard), generalPasteboard];
    if pasteboard.is_null() {
        reply(ctx, 204, ptr::null(), ptr::null(), 0);
        return;
    }
    let text: *mut AnyObject = msg_send![pasteboard, stringForType: NSPasteboardTypeString];
    let bytes: *const c_char = if text.is_null() {
        ptr::null()
    } else {
        msg_send![text, UTF8String]
    };
    if bytes.is_null() {
        reply(ctx, 204, ptr::null(), ptr::null(), 0);
    } else {
        reply(
            ctx,
            200,
            c"text/plain".as_ptr(),
            bytes.cast(),
            CStr::from_ptr(bytes).to_bytes().len() as i32,
        );
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_write(text: *const c_char) -> i32 {
    let pasteboard: *mut AnyObject = msg_send![class!(NSPasteboard), generalPasteboard];
    let _: isize = msg_send![pasteboard, clearContents];
    if text.is_null() {
        return 1;
    }
    let Some(value) = string(text) else {
        return 0;
    };
    let ok: Bool = msg_send![pasteboard, setString: &*value, forType: NSPasteboardTypeString];
    i32::from(ok.as_bool())
}

#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_write_formats(
    text: *const c_char,
    html: *const c_char,
    sensitive: i32,
) -> i32 {
    if text.is_null() || (html.is_null() && sensitive == 0) {
        return 0;
    }
    let item: *mut AnyObject = msg_send![class!(NSPasteboardItem), new];
    if item.is_null() {
        return 0;
    }
    let mut ok = true;
    if sensitive != 0 {
        let data: *mut AnyObject = msg_send![class!(NSData), data];
        let kind = NSString::from_str("org.nspasteboard.ConcealedType");
        let result: Bool = msg_send![item, setData: data, forType: &*kind];
        ok &= result.as_bool();
    }
    if !html.is_null() {
        let Some(value) = string(html) else {
            let _: () = msg_send![item, release];
            return 0;
        };
        let result: Bool = msg_send![item, setString: &*value, forType: NSPasteboardTypeHTML];
        ok &= result.as_bool();
    }
    let Some(value) = string(text) else {
        let _: () = msg_send![item, release];
        return 0;
    };
    let result: Bool = msg_send![item, setString: &*value, forType: NSPasteboardTypeString];
    ok &= result.as_bool();
    if ok {
        let list: *mut AnyObject = msg_send![class!(NSArray), arrayWithObject: item];
        let pasteboard: *mut AnyObject = msg_send![class!(NSPasteboard), generalPasteboard];
        let _: isize = msg_send![pasteboard, clearContents];
        let result: Bool = msg_send![pasteboard, writeObjects: list];
        ok = result.as_bool();
    }
    let _: () = msg_send![item, release];
    i32::from(ok)
}

#[no_mangle]
pub unsafe extern "C" fn sp_open_url(value: *const c_char) -> i32 {
    if value.is_null() {
        return 0;
    }
    let Some(text) = string(value) else {
        return 0;
    };
    let url: *mut AnyObject = msg_send![class!(NSURL), URLWithString: &*text];
    if url.is_null() {
        return 0;
    }
    let workspace: *mut AnyObject = msg_send![class!(NSWorkspace), sharedWorkspace];
    let ok: Bool = msg_send![workspace, openURL: url];
    i32::from(ok.as_bool())
}

#[no_mangle]
pub unsafe extern "C" fn sp_open_path(value: *const c_char) -> i32 {
    if value.is_null() {
        return 0;
    }
    let Some(path) = string(value) else {
        return 0;
    };
    let url: *mut AnyObject = msg_send![class!(NSURL), fileURLWithPath: &*path];
    let workspace: *mut AnyObject = msg_send![class!(NSWorkspace), sharedWorkspace];
    let ok: Bool = msg_send![workspace, openURL: url];
    i32::from(ok.as_bool())
}

#[no_mangle]
pub unsafe extern "C" fn sp_reveal_paths(count: i32, paths: *const *const c_char) -> i32 {
    if paths.is_null() || !(1..=64).contains(&count) {
        return 0;
    }
    let urls: *mut AnyObject = msg_send![class!(NSMutableArray), arrayWithCapacity: count as usize];
    for path in std::slice::from_raw_parts(paths, count as usize) {
        if path.is_null() {
            return 0;
        }
        let Some(text) = string(*path) else {
            return 0;
        };
        let url: *mut AnyObject = msg_send![class!(NSURL), fileURLWithPath: &*text];
        if url.is_null() {
            return 0;
        }
        let _: () = msg_send![urls, addObject: url];
    }
    let workspace: *mut AnyObject = msg_send![class!(NSWorkspace), sharedWorkspace];
    let _: () = msg_send![workspace, activateFileViewerSelectingURLs: urls];
    1
}
