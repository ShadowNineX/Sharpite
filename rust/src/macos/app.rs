//! Application lifecycle, launch events and system appearance.
pub(super) use super::dock::{set_actions, set_progress};
use super::*;
use block2::RcBlock;
use dispatch2::DispatchQueue;
use objc2::runtime::{AnyClass, ClassBuilder, Sel};
use objc2::sel;
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
};
use objc2_app_kit::{
    NSApplication, NSApplicationActivationPolicy, NSApplicationDidBecomeActiveNotification,
    NSApplicationWillResignActiveNotification, NSEventMask, NSEventModifierFlags, NSEventType,
};
use objc2_foundation::{NSPoint, NSString};
use std::ffi::c_void;
use std::ptr::null;
use std::sync::OnceLock;

#[link(name = "AppKit", kind = "framework")]
extern "C" {}

type Obj = *mut AnyObject;
pub(super) unsafe fn application() -> Obj {
    msg_send![class!(NSApplication), sharedApplication]
}

pub(super) fn can_release_cursor_with_escape() -> bool {
    !MONITOR.get().is_null()
}

pub(super) unsafe fn handle_key_down(event: Obj, key_window: impl FnOnce() -> Obj) -> Obj {
    let characters: Obj = msg_send![event, charactersIgnoringModifiers];
    let flags: NSEventModifierFlags = msg_send![event, modifierFlags];
    let modifiers = NSEventModifierFlags::Shift
        | NSEventModifierFlags::Control
        | NSEventModifierFlags::Option
        | NSEventModifierFlags::Command;
    let escape = !characters.is_null() && !flags.intersects(modifiers) && {
        let length: usize = msg_send![characters, length];
        let first = if length == 1 { msg_send![characters, characterAtIndex: 0usize] } else { 0u16 };
        first == 0x1b
    };
    if !escape {
        return event;
    }
    if cursor_grab::owns_lock() {
        // The first Escape belongs to the existing cursor lock.
        return if cursor_grab::release_escape() { null_mut() } else { event };
    }
    let repeat: Bool = msg_send![event, isARepeat];
    if repeat.as_bool() {
        return event;
    }
    let window: Obj = msg_send![event, window];
    if let Some(target) = transient_hide::escape_target(window, key_window()) {
        webview::sp_hide(target.id);
        return null_mut();
    }
    event
}

#[no_mangle]
pub unsafe extern "C" fn sp_theme() -> i32 {
    if !objc2::available!(macos = 10.14) {
        return 0;
    }
    let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
    let appearance: *mut AnyObject = msg_send![app, effectiveAppearance];
    if appearance.is_null() {
        return 0;
    }
    let aqua: *mut AnyObject =
        msg_send![class!(NSString), stringWithUTF8String: c"NSAppearanceNameAqua".as_ptr()];
    let dark: *mut AnyObject =
        msg_send![class!(NSString), stringWithUTF8String: c"NSAppearanceNameDarkAqua".as_ptr()];
    let names = [aqua, dark];
    let array: *mut AnyObject =
        msg_send![class!(NSArray), arrayWithObjects: names.as_ptr(), count: names.len()];
    let match_name: *mut AnyObject =
        msg_send![appearance, bestMatchFromAppearancesWithNames: array];
    if match_name.is_null() {
        return 0;
    }
    let is_dark: Bool = msg_send![match_name, isEqualToString: dark];
    i32::from(is_dark.as_bool())
}

thread_local! {
    static HANDLER:Cell<Obj>=const {Cell::new(null_mut())};
    static MONITOR:Cell<Obj>=const {Cell::new(null_mut())};
    static MOUSE:Cell<Obj>=const {Cell::new(null_mut())};
}

unsafe extern "C-unwind" fn handle_url(_: Obj, _: Sel, event: Obj, _: Obj) {
    if is_quitting() || event.is_null() {
        return;
    }
    let descriptor: Obj = msg_send![event,paramDescriptorForKeyword:u32::from_be_bytes(*b"----")];
    if descriptor.is_null() {
        return;
    }
    let value: Obj = msg_send![descriptor, stringValue];
    if !value.is_null() {
        let length: usize = msg_send![value, length];
        if length <= 65536 {
            let url: *const c_char = msg_send![value, UTF8String];
            emit(0, SP_OPEN_URL, url, null());
        }
    }
}

unsafe extern "C-unwind" fn theme_changed(_: Obj, _: Sel, _: Obj) {
    if !is_quitting() {
        let value = if sp_theme() != 0 { c"dark" } else { c"light" };
        emit(0, SP_THEME_CHANGED, value.as_ptr(), null());
    }
}

unsafe extern "C-unwind" fn cursor_activation_changed(_: Obj, selector: Sel, _: Obj) {
    if selector == sel!(cursorWillResignActive:) {
        cursor_grab::release_app();
    } else {
        cursor_grab::retry_restore();
    }
}

unsafe fn event_handler() -> &'static AnyClass {
    static CLASS: OnceLock<&AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut b = ClassBuilder::new(c"SharpiteAppEventHandler", class!(NSObject)).unwrap();
        b.add_method(
            sel!(openURL:reply:),
            handle_url as unsafe extern "C-unwind" fn(_, _, _, _),
        );
        b.add_method(
            sel!(appearanceDidChange:),
            theme_changed as unsafe extern "C-unwind" fn(_, _, _),
        );
        for selector in [sel!(cursorWillResignActive:), sel!(cursorDidBecomeActive:)] {
            b.add_method(
                selector,
                cursor_activation_changed as unsafe extern "C-unwind" fn(_, _, _),
            );
        }
        b.register()
    })
}

const GET_URL: u32 = u32::from_be_bytes(*b"GURL");

unsafe fn set_mouse(event: Obj) {
    let next: Obj = if event.is_null() {
        null_mut()
    } else {
        msg_send![event, retain]
    };
    let old = MOUSE.replace(next);
    if !old.is_null() {
        let _: () = msg_send![old, release];
    }
}

pub(super) unsafe fn drag(window: Obj) {
    let event = MOUSE.get();
    if event.is_null() {
        return;
    }
    let source: Obj = msg_send![event, window];
    let pressed: usize = msg_send![class!(NSEvent), pressedMouseButtons];
    let info: Obj = msg_send![class!(NSProcessInfo), processInfo];
    let now: f64 = msg_send![info, systemUptime];
    let then: f64 = msg_send![event, timestamp];
    if source == window && pressed & 1 != 0 && (0.0..1.0).contains(&(now - then)) {
        MOUSE.set(null_mut());
        let _: () = msg_send![window,performWindowDragWithEvent:event];
        let _: () = msg_send![event, release];
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_init(
    callback: sp_event_fn,
    asset: sp_asset_fn,
    upload: sp_upload_fn,
) -> i32 {
    initialize(callback, asset, upload, None)
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_init_with_activation_policy(
    callback: sp_event_fn,
    asset: sp_asset_fn,
    upload: sp_upload_fn,
    policy: i32,
) -> i32 {
    let Some(policy) = activation_policy::from_raw(policy) else { return -1 };
    initialize(callback, asset, upload, Some(policy))
}

unsafe fn initialize(
    callback: sp_event_fn,
    asset: sp_asset_fn,
    upload: sp_upload_fn,
    policy: Option<NSApplicationActivationPolicy>,
) -> i32 {
    let Some(event) = callback else { return 0 };
    if asset.is_none()
        || upload.is_none()
        || is_initialized()
        || objc2::MainThreadMarker::new().is_none()
    {
        return 0;
    }
    if let Some(policy) = policy {
        let mtm = objc2::MainThreadMarker::new().expect("main AppKit thread");
        if !activation_policy::apply(&NSApplication::sharedApplication(mtm), policy) {
            return -1;
        }
    }
    EVENTS.store(event as *mut (), Ordering::Release);
    QUITTING.store(false, Ordering::Release);
    assets::configure_callbacks(asset, upload);
    let app = application();
    dock::setup();
    let handler: Obj = msg_send![event_handler(), new];
    HANDLER.set(handler);
    let center: Obj = msg_send![class!(NSDistributedNotificationCenter), defaultCenter];
    let _: () = msg_send![center,addObserver:handler,selector:sel!(appearanceDidChange:),
        name:&*NSString::from_str("AppleInterfaceThemeChangedNotification"),object:null_mut::<AnyObject>()];
    let local_center: Obj = msg_send![class!(NSNotificationCenter), defaultCenter];
    for (selector, name) in [
        (sel!(cursorWillResignActive:), NSApplicationWillResignActiveNotification),
        (sel!(cursorDidBecomeActive:), NSApplicationDidBecomeActiveNotification),
    ] {
        let _: () = msg_send![local_center, addObserver: handler, selector: selector,
            name: name, object: app];
    }
    if policy.is_none() {
        let _: Bool = msg_send![app,setActivationPolicy:0isize];
    }
    let manager: Obj = msg_send![class!(NSAppleEventManager), sharedAppleEventManager];
    let _: () = msg_send![manager,setEventHandler:handler,andSelector:sel!(openURL:reply:),forEventClass:GET_URL,andEventID:GET_URL];
    let _: () = msg_send![app, finishLaunching];
    // Deliver launch requests already queued by Launch Services before the
    // first WKWebView starts. Later opens follow the normal AppKit event loop.
    let past: Obj = msg_send![class!(NSDate), distantPast];
    for _ in 0..64 {
        let next: Obj = msg_send![app,nextEventMatchingMask:usize::MAX,untilDate:past,
            inMode:objc2_foundation::NSDefaultRunLoopMode,dequeue:Bool::YES];
        if next.is_null() {
            break;
        }
        let _: () = msg_send![app,sendEvent:next];
    }
    let watch = RcBlock::new(|event: Obj| -> Obj {
        let kind: NSEventType = msg_send![event, type];
        if kind == NSEventType::KeyDown {
            return handle_key_down(event, || msg_send![app, keyWindow]);
        }
        set_mouse(if kind == NSEventType::LeftMouseDown { event } else { null_mut() });
        event
    });
    let mask = NSEventMask::LeftMouseDown | NSEventMask::LeftMouseUp | NSEventMask::KeyDown;
    let monitor: Obj =
        msg_send![class!(NSEvent),addLocalMonitorForEventsMatchingMask:mask,handler:&*watch];
    if !monitor.is_null() {
        MONITOR.set(msg_send![monitor, retain])
    }
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_run() {
    let app = application();
    if activation_policy::permits_windows() {
        let _: () = msg_send![app,activateIgnoringOtherApps:Bool::YES];
    }
    let _: () = msg_send![app, run];
}

#[no_mangle]
pub extern "C" fn sp_wake() {
    DispatchQueue::main().exec_async(|| unsafe {
        emit(0, SP_WAKE, null(), null());
    });
}

#[no_mangle]
pub unsafe extern "C" fn sp_quit() {
    if QUITTING.swap(true, Ordering::AcqRel) || !is_initialized() {
        return;
    }
    let app = application();
    cursor_grab::release_app();
    let manager: Obj = msg_send![class!(NSAppleEventManager), sharedAppleEventManager];
    let _: () = msg_send![manager,removeEventHandlerForEventClass:GET_URL,andEventID:GET_URL];
    let handler = HANDLER.replace(null_mut());
    let center: Obj = msg_send![class!(NSDistributedNotificationCenter), defaultCenter];
    let _: () = msg_send![center,removeObserver:handler];
    let local_center: Obj = msg_send![class!(NSNotificationCenter), defaultCenter];
    let _: () = msg_send![local_center, removeObserver: handler];
    let _: () = msg_send![handler, release];
    let monitor = MONITOR.replace(null_mut());
    if !monitor.is_null() {
        let _: () = msg_send![class!(NSEvent),removeMonitor:monitor];
        let _: () = msg_send![monitor, release];
    }
    set_mouse(null_mut());
    dock::shutdown();
    app_icon::cleanup();
    let windows = WINDOWS.with_borrow(|windows| windows.values().cloned().collect::<Vec<_>>());
    for w in windows {
        input_enabled::detach(&w);
        if entry(w.id).is_some_and(|current| Rc::ptr_eq(&current, &w)) {
            let _: () = msg_send![w.window, close];
        }
    }
    services::shutdown();
    assets::shutdown();
    cursor_grab::retry_restore();
    EVENTS.store(null_mut(), Ordering::Release);
    let _: () = msg_send![app,stop:null_mut::<AnyObject>()];
    let event: Obj = msg_send![class!(NSEvent),otherEventWithType:15usize,location:NSPoint::new(0.,0.),
       modifierFlags:0usize,timestamp:0.0f64,windowNumber:0isize,context:null_mut::<AnyObject>(),
       subtype:0i16,data1:0isize,data2:0isize];
    let _: () = msg_send![app,postEvent:event,atStart:Bool::NO];
}

#[no_mangle]
pub unsafe extern "C" fn sp_app_icon(_: *const c_char, image: *const c_void, length: i32) {
    if image.is_null() || length <= 0 {
        return;
    }
    let bundle: Obj = msg_send![class!(NSBundle), mainBundle];
    let info: Obj = msg_send![bundle, infoDictionary];
    for key in ["CFBundleIconFile", "CFBundleIconName", "CFBundleIcons"] {
        let stored: Obj = msg_send![info,objectForKey:&*NSString::from_str(key)];
        if !stored.is_null() {
            return;
        }
    }
    let data: Obj = msg_send![class!(NSData),dataWithBytes:image,length:length as usize];
    let icon: Obj = msg_send![class!(NSImage), alloc];
    let icon: Obj = msg_send![icon,initWithData:data];
    if !icon.is_null() {
        app_icon::set_startup(icon);
        let _: () = msg_send![icon, release];
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_app_icon_file(path: *const c_char) -> i32 {
    if path.is_null() {
        return 0;
    }
    let file: Obj = msg_send![class!(NSString),stringWithUTF8String:path];
    let absolute: Bool = msg_send![file, isAbsolutePath];
    if !absolute.as_bool() {
        return 0;
    }
    let ext: Obj = msg_send![file, pathExtension];
    let comparison: isize = msg_send![ext,caseInsensitiveCompare:&*NSString::from_str("png")];
    if comparison != 0 {
        return 0;
    }
    let icon: Obj = msg_send![class!(NSImage), alloc];
    let icon: Obj = msg_send![icon,initWithContentsOfFile:file];
    if icon.is_null() {
        return 0;
    }
    let valid: Bool = msg_send![icon, isValid];
    if valid.as_bool() {
        app_icon::set_startup(icon);
    }
    let _: () = msg_send![icon, release];
    valid.as_bool() as i32
}
