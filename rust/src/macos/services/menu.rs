use crate::abi::*;
use objc2::{
    class, msg_send,
    runtime::{AnyClass, AnyObject, Bool},
    sel,
};
use objc2_foundation::{NSPoint, NSSize, NSString};
use std::{
    cell::RefCell,
    collections::HashMap,
    ffi::{c_char, c_void, CStr, CString},
    ptr,
    sync::OnceLock,
};

#[link(name = "UserNotifications", kind = "framework")]
extern "C" {}
#[link(name = "objc")]
extern "C" {
    fn objc_allocateClassPair(
        parent: *const AnyClass,
        name: *const c_char,
        extra: usize,
    ) -> *mut AnyClass;
    fn objc_registerClassPair(class: *mut AnyClass);
    fn class_addMethod(
        class: *mut AnyClass,
        selector: objc2::runtime::Sel,
        implementation: *const c_void,
        types: *const c_char,
    ) -> bool;
    fn objc_setAssociatedObject(
        object: *mut AnyObject,
        key: *const c_void,
        value: *mut AnyObject,
        policy: usize,
    );
    fn objc_getAssociatedObject(object: *mut AnyObject, key: *const c_void) -> *mut AnyObject;
}
static WINDOW_KEY: u8 = 1;
static KIND_KEY: u8 = 2;
static TARGET_KEY: u8 = 3;
thread_local! {
    static MENUS: RefCell<HashMap<i32, *mut AnyObject>> = RefCell::new(HashMap::new());
    static TRAY: RefCell<*mut AnyObject> = const { RefCell::new(ptr::null_mut()) };
}
unsafe extern "C" fn clicked(target: *mut AnyObject, _: objc2::runtime::Sel, item: *mut AnyObject) {
    let id: *mut AnyObject = objc_getAssociatedObject(target, (&WINDOW_KEY as *const u8).cast());
    let kind: *mut AnyObject = objc_getAssociatedObject(target, (&KIND_KEY as *const u8).cast());
    let id: i32 = msg_send![id, intValue];
    let kind: i32 = msg_send![kind, intValue];
    let tag: isize = msg_send![item, tag];
    if let Ok(value) = CString::new(tag.to_string()) {
        super::super::emit(id, kind, value.as_ptr(), ptr::null());
    }
}
unsafe fn target_class() -> *const AnyClass {
    static CLASS: OnceLock<usize> = OnceLock::new();
    *CLASS.get_or_init(|| {
        let cls = objc_allocateClassPair(class!(NSObject), c"SharpiteRustMenuTarget".as_ptr(), 0);
        assert!(!cls.is_null());
        assert!(class_addMethod(
            cls,
            sel!(click:),
            clicked as *const c_void,
            c"v@:@".as_ptr()
        ));
        objc_registerClassPair(cls);
        cls as usize
    }) as *const AnyClass
}
unsafe fn text(value: *const c_char) -> String {
    if value.is_null() {
        String::new()
    } else {
        CStr::from_ptr(value).to_string_lossy().into_owned()
    }
}
unsafe fn build_menu(window: i32, input: *const c_char, kind: i32) -> *mut AnyObject {
    let empty = NSString::from_str("");
    let root: *mut AnyObject = msg_send![class!(NSMenu), alloc];
    let root: *mut AnyObject = msg_send![root, initWithTitle: &*empty];
    let _: () = msg_send![root, setAutoenablesItems: Bool::NO];
    let target: *mut AnyObject = msg_send![target_class(), new];
    let id: *mut AnyObject = msg_send![class!(NSNumber), numberWithInt: window];
    let typ: *mut AnyObject = msg_send![class!(NSNumber), numberWithInt: kind];
    objc_setAssociatedObject(target, (&WINDOW_KEY as *const u8).cast(), id, 1);
    objc_setAssociatedObject(target, (&KIND_KEY as *const u8).cast(), typ, 1);
    objc_setAssociatedObject(root, (&TARGET_KEY as *const u8).cast(), target, 1);
    let _: () = msg_send![target, release];
    let mut levels = vec![root];
    let source = text(input);
    let lines: Vec<_> = source.split('\n').collect();
    for (i, line) in lines.iter().enumerate() {
        if line.is_empty() && i + 1 == lines.len() {
            break;
        }
        let parts: Vec<_> = line.split('\t').collect();
        let structured = parts.len() >= 5;
        let parse = |s: &str| s.trim().parse::<i64>().unwrap_or(0);
        let depth = if structured { parse(parts[0]) } else { 0 };
        let flags = if structured {
            parse(parts[1])
        } else if *line == "-" {
            1
        } else {
            0
        };
        let mods = if structured { parse(parts[2]) } else { 0 };
        if depth < 0 || depth > 31 || depth as usize >= levels.len() {
            continue;
        }
        levels.truncate(depth as usize + 1);
        if flags & 1 != 0 {
            let separator: *mut AnyObject = msg_send![class!(NSMenuItem), separatorItem];
            let _: () = msg_send![levels[depth as usize], addItem: separator];
            continue;
        }
        let label = NSString::from_str(if structured { parts[4] } else { line });
        let mut key = if structured {
            parts[3].to_lowercase()
        } else {
            String::new()
        };
        if let Some(number) = key.strip_prefix('f').and_then(|v| v.parse::<u32>().ok()) {
            if (1..=24).contains(&number) {
                key = char::from_u32(0xf704 + number - 1).unwrap().to_string();
            }
        }
        if key.encode_utf16().count() != 1 {
            key.clear();
        }
        let key = NSString::from_str(&key);
        let item: *mut AnyObject = msg_send![class!(NSMenuItem), alloc];
        let action = if flags & 2 != 0 {
            None
        } else {
            Some(sel!(click:))
        };
        let item: *mut AnyObject =
            msg_send![item, initWithTitle: &*label, action: action, keyEquivalent: &*key];
        let _: () = msg_send![item, setTag: i as isize];
        let _: () = msg_send![item, setTarget: target];
        let _: () = msg_send![item, setEnabled: Bool::new(flags & 16 == 0)];
        let _: () = msg_send![item, setState: if flags & 12 == 12 {1isize} else {0isize}];
        let mask: usize = ((mods as usize & 1) << 19)
            | ((mods as usize & 2) << 17)
            | ((mods as usize & 4) << 15)
            | ((mods as usize & 8) << 17);
        let _: () = msg_send![item, setKeyEquivalentModifierMask: mask];
        let _: () = msg_send![levels[depth as usize], addItem: item];
        if flags & 2 != 0 {
            let sub: *mut AnyObject = msg_send![class!(NSMenu), alloc];
            let sub: *mut AnyObject = msg_send![sub, initWithTitle: &*label];
            let _: () = msg_send![sub, setAutoenablesItems: Bool::NO];
            let _: () = msg_send![item, setSubmenu: sub];
            levels.push(sub);
            let _: () = msg_send![sub, release];
        }
        let _: () = msg_send![item, release];
    }
    root
}
#[no_mangle]
pub unsafe extern "C" fn sp_context_menu(id: i32, input: *const c_char) -> i32 {
    let window = super::super::get_window(id);
    if window.is_null() {
        return 0;
    }
    let view = super::super::get_view(id);
    let point: NSPoint = msg_send![window, mouseLocationOutsideOfEventStream];
    let point: NSPoint =
        msg_send![view, convertPoint: point, fromView: ptr::null_mut::<AnyObject>()];
    let menu = build_menu(id, input, SP_CONTEXT);
    let _: Bool = msg_send![menu, popUpMenuPositioningItem: ptr::null_mut::<AnyObject>(), atLocation: point, inView: view];
    let _: () = msg_send![menu, release];
    1
}
#[no_mangle]
pub unsafe extern "C" fn sp_menu(id: i32, input: *const c_char) -> i32 {
    let window = super::super::get_window(id);
    if window.is_null() {
        return 0;
    }
    let empty = NSString::from_str("");
    let root: *mut AnyObject = msg_send![class!(NSMenu), alloc];
    let root: *mut AnyObject = msg_send![root, initWithTitle: &*empty];
    let item: *mut AnyObject = msg_send![class!(NSMenuItem), alloc];
    let item: *mut AnyObject = msg_send![item, initWithTitle: &*empty, action: None::<objc2::runtime::Sel>, keyEquivalent: &*empty];
    let child = build_menu(id, input, SP_MENU);
    let _: () = msg_send![item, setSubmenu: child];
    let _: () = msg_send![child, release];
    let _: () = msg_send![root, addItem: item];
    let _: () = msg_send![item, release];
    let old = MENUS.with(|menus| menus.borrow_mut().insert(id, root));
    if let Some(old) = old {
        let _: () = msg_send![old, release];
    }
    let key: Bool = msg_send![window, isKeyWindow];
    if key.as_bool() {
        window_became_key(id);
    }
    1
}
pub(super) unsafe fn window_became_key(id: i32) {
    let menu = MENUS
        .with(|menus| menus.borrow().get(&id).copied())
        .unwrap_or(ptr::null_mut());
    let menu: *mut AnyObject = if menu.is_null() {
        menu
    } else {
        msg_send![menu, retain]
    };
    let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
    let _: () = msg_send![app, setMainMenu: menu];
    if !menu.is_null() {
        let _: () = msg_send![menu, release];
    }
}
pub(super) unsafe fn window_closed(id: i32) {
    let menu = MENUS.with(|menus| menus.borrow_mut().remove(&id));
    if let Some(menu) = menu {
        let _: () = msg_send![menu, release];
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_tray(
    tooltip: *const c_char,
    icon: *const c_char,
    menu: *const c_char,
) -> i32 {
    let mut item = TRAY.with(|slot| *slot.borrow());
    if item.is_null() {
        let bar: *mut AnyObject = msg_send![class!(NSStatusBar), systemStatusBar];
        item = msg_send![bar, statusItemWithLength: -1.0f64];
        if item.is_null() {
            return 0;
        }
        let owned: *mut AnyObject = msg_send![item, retain];
        TRAY.with(|slot| *slot.borrow_mut() = owned);
    }
    let item: *mut AnyObject = msg_send![item, retain];
    let button: *mut AnyObject = msg_send![item, button];
    let tooltip = NSString::from_str(&text(tooltip));
    if !button.is_null() {
        let _: () = msg_send![button, setToolTip: &*tooltip];
    }
    let icon_path = text(icon);
    let image: *mut AnyObject = if icon_path.is_empty() {
        let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
        let original: *mut AnyObject = msg_send![app, applicationIconImage];
        let image: *mut AnyObject = if original.is_null() {
            ptr::null_mut()
        } else {
            msg_send![original, copy]
        };
        if !image.is_null() {
            let _: () = msg_send![image, setSize: NSSize::new(18.0,18.0)];
        }
        image
    } else {
        let path = NSString::from_str(&icon_path);
        let image: *mut AnyObject = msg_send![class!(NSImage), alloc];
        msg_send![image, initWithContentsOfFile: &*path]
    };
    if !button.is_null() {
        let _: () = msg_send![button, setImage: image];
    }
    if !image.is_null() {
        let _: () = msg_send![image, release];
    }
    let menu = build_menu(0, menu, SP_MENU);
    let _: () = msg_send![item, setMenu: menu];
    let _: () = msg_send![menu, release];
    let _: () = msg_send![item, release];
    1
}
pub(super) unsafe fn remove_tray() {
    let item = TRAY.with(|slot| slot.replace(ptr::null_mut()));
    if !item.is_null() {
        let bar: *mut AnyObject = msg_send![class!(NSStatusBar), systemStatusBar];
        let _: () = msg_send![bar, removeStatusItem: item];
        let _: () = msg_send![item, release];
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_notify(title: *const c_char, body: *const c_char) -> i32 {
    let center: *mut AnyObject =
        msg_send![class!(UNUserNotificationCenter), currentNotificationCenter];
    let content: *mut AnyObject = msg_send![class!(UNMutableNotificationContent), new];
    let title = NSString::from_str(&text(title));
    let body = NSString::from_str(&text(body));
    let _: () = msg_send![content, setTitle: &*title];
    let _: () = msg_send![content, setBody: &*body];
    let uuid: *mut AnyObject = msg_send![class!(NSUUID), UUID];
    let identifier: *mut AnyObject = msg_send![uuid, UUIDString];
    let request: *mut AnyObject = msg_send![class!(UNNotificationRequest), requestWithIdentifier: identifier, content: content, trigger: ptr::null_mut::<AnyObject>()];
    let _: () = msg_send![center, addNotificationRequest: request, withCompletionHandler: ptr::null_mut::<AnyObject>()];
    let _: () = msg_send![content, release];
    SP_NOTIFICATION_SUBMITTED
}

pub(super) unsafe fn shutdown() {
    let menus = MENUS.with(|menus| {
        menus
            .borrow_mut()
            .drain()
            .map(|(_, menu)| menu)
            .collect::<Vec<_>>()
    });
    for menu in menus {
        let _: () = msg_send![menu, release];
    }
    remove_tray();
}

pub(super) unsafe fn tray_button() -> *mut AnyObject {
    TRAY.with(|slot| {
        let item = *slot.borrow();
        if item.is_null() {
            return ptr::null_mut();
        }
        let visible: Bool = msg_send![item, isVisible];
        if !visible.as_bool() {
            return ptr::null_mut();
        }
        msg_send![item, button]
    })
}
