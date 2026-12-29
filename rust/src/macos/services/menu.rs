use crate::abi::*;
use objc2::{
    class, msg_send,
    rc::Retained,
    runtime::{AnyClass, AnyObject, Bool},
    sel,
};
use objc2_app_kit::{NSEventMask, NSEventModifierFlags, NSEventType};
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
const SECTION_HEADER: i64 = 32;
const APPLICATION_ROLE_SHIFT: u32 = 6;
const CONFIGURED_ABOUT: i64 = 16 | (5 << APPLICATION_ROLE_SHIFT);

fn application_role(flags: i64) -> Option<(objc2::runtime::Sel, &'static str, NSEventModifierFlags)> {
    // The disabled bit keeps this entry inert with older native adapters.
    if flags & ((1 << APPLICATION_ROLE_SHIFT) - 1) != 16 {
        return None;
    }
    let command = NSEventModifierFlags::Command;
    let none = NSEventModifierFlags::empty();
    Some(match flags >> APPLICATION_ROLE_SHIFT {
        1 => (sel!(orderFrontStandardAboutPanel:), "", none),
        2 => (sel!(hide:), "h", command),
        3 => (sel!(hideOtherApplications:), "h", command | NSEventModifierFlags::Option),
        4 => (sel!(unhideAllApplications:), "", none),
        _ => return None,
    })
}

#[derive(Default)]
struct TrayActivation {
    enabled: bool,
    menu: Option<Retained<AnyObject>>,
    tracking: Option<Retained<AnyObject>>,
}

thread_local! {
    static MENUS: RefCell<HashMap<i32, *mut AnyObject>> = RefCell::new(HashMap::new());
    static TRAY: RefCell<*mut AnyObject> = const { RefCell::new(ptr::null_mut()) };
    static TRAY_ACTIVATION: RefCell<TrayActivation> = RefCell::new(TrayActivation::default());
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
        assert!(class_addMethod(
            cls,
            sel!(activateTray:),
            tray_activated as *const c_void,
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
        if let Some((action, key, modifiers)) = application_role(flags) {
            let app = super::super::app::application();
            let supported: Bool = msg_send![app, respondsToSelector: action];
            if supported.as_bool() {
                let key = NSString::from_str(key);
                let item: *mut AnyObject = msg_send![class!(NSMenuItem), alloc];
                let item: *mut AnyObject =
                    msg_send![item, initWithTitle: &*label, action: action, keyEquivalent: &*key];
                let _: () = msg_send![item, setTag: i as isize];
                let _: () = msg_send![item, setTarget: app];
                let _: () = msg_send![item, setEnabled: Bool::YES];
                let _: () = msg_send![item, setKeyEquivalentModifierMask: modifiers];
                let _: () = msg_send![levels[depth as usize], addItem: item];
                let _: () = msg_send![item, release];
                continue;
            }
        }
        let header = flags & SECTION_HEADER != 0;
        if header && objc2::available!(macos = 14.0) {
            let item: *mut AnyObject =
                msg_send![class!(NSMenuItem), sectionHeaderWithTitle: &*label];
            let _: () = msg_send![levels[depth as usize], addItem: item];
            continue;
        }
        // A configured About uses the existing click target. Older readers leave the disabled bit in force.
        let configured_about = flags == CONFIGURED_ABOUT;
        let inert = header || (flags >> APPLICATION_ROLE_SHIFT != 0 && !configured_about);
        let mut key = if structured && !inert {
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
        let action = if inert || flags & 2 != 0 {
            None
        } else {
            Some(sel!(click:))
        };
        let item: *mut AnyObject =
            msg_send![item, initWithTitle: &*label, action: action, keyEquivalent: &*key];
        let _: () = msg_send![item, setTag: i as isize];
        if !inert {
            let _: () = msg_send![item, setTarget: target];
        }
        let _: () =
            msg_send![item, setEnabled: Bool::new(!inert && (flags & 16 == 0 || configured_about))];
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
pub unsafe extern "C" fn sp_tray_activation(enabled: i32) -> i32 {
    if objc2::MainThreadMarker::new().is_none()
        || !super::super::is_initialized()
        || super::super::is_quitting()
    {
        return 0;
    }
    let enabled = enabled != 0;
    TRAY_ACTIVATION.with_borrow_mut(|activation| {
        if activation.enabled != enabled && TRAY.with_borrow(|item| !item.is_null()) {
            return 0;
        }
        activation.enabled = enabled;
        1
    })
}

unsafe fn configure_tray_button(item: *mut AnyObject, button: *mut AnyObject) {
    let target: *mut AnyObject = msg_send![target_class(), new];
    objc_setAssociatedObject(item, (&TARGET_KEY as *const u8).cast(), target, 1);
    let _: () = msg_send![target, release];
    let _: () = msg_send![button, setTarget: target];
    let _: () = msg_send![button, setAction: Some(sel!(activateTray:))];
    let mask = NSEventMask::LeftMouseUp | NSEventMask::RightMouseUp;
    let _: isize = msg_send![button, sendActionOn: mask];
}

unsafe extern "C" fn tray_activated(
    _: *mut AnyObject,
    _: objc2::runtime::Sel,
    button: *mut AnyObject,
) {
    let item = TRAY.with_borrow(|item| Retained::retain(*item));
    let Some(item) = item else { return };
    let current_button: *mut AnyObject = msg_send![&*item, button];
    if button.is_null() || button != current_button || super::super::is_quitting() {
        return;
    }
    let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
    let event: *mut AnyObject = msg_send![app, currentEvent];
    if event.is_null() {
        super::super::emit(0, SP_TRAY_ACTIVATED, c"unknown".as_ptr(), ptr::null());
        return;
    }
    let kind: NSEventType = msg_send![event, type];
    let modifiers: NSEventModifierFlags = msg_send![event, modifierFlags];
    let window: *mut AnyObject = msg_send![button, window];
    let event_window: *mut AnyObject = msg_send![event, window];
    let targets_button = !window.is_null() && event_window == window;
    let left = matches!(kind, NSEventType::LeftMouseDown | NSEventType::LeftMouseUp);
    let right = matches!(kind, NSEventType::RightMouseDown | NSEventType::RightMouseUp);
    if targets_button && (right || (left && modifiers.contains(NSEventModifierFlags::Control))) {
        show_tray_menu(&item);
        return;
    }
    let source = if left && targets_button {
        c"pointer"
    } else if targets_button && matches!(kind, NSEventType::KeyDown | NSEventType::KeyUp) {
        c"keyboard"
    } else {
        // AppKit can invoke the action without a corresponding input event.
        c"unknown"
    };
    super::super::emit(0, SP_TRAY_ACTIVATED, source.as_ptr(), ptr::null());
}

unsafe fn show_tray_menu(item: &AnyObject) {
    let menu = TRAY_ACTIVATION.with_borrow_mut(|activation| {
        if activation.tracking.is_some() {
            return None;
        }
        let menu = activation.menu.clone()?;
        activation.tracking = Some(menu.clone());
        Some(menu)
    });
    let Some(menu) = menu else { return };
    // Let AppKit anchor and track the menu for the status item. Tracking can
    // dispatch an action that replaces the menu or quits the app.
    let _: () = msg_send![item, popUpStatusItemMenu: &*menu];
    TRAY_ACTIVATION.with_borrow_mut(|activation| activation.tracking = None);
}

#[no_mangle]
pub unsafe extern "C" fn sp_tray_tooltip(tooltip: *const c_char) -> i32 {
    if super::super::is_quitting() || tooltip.is_null() {
        return 0;
    }
    let Some(item) = TRAY.with_borrow(|slot| Retained::retain(*slot)) else {
        return 0;
    };
    let button: *mut AnyObject = msg_send![&*item, button];
    if button.is_null() {
        return 0;
    }
    let tooltip = text(tooltip);
    let tooltip = (!tooltip.is_empty()).then(|| NSString::from_str(&tooltip));
    let _: () = msg_send![button, setToolTip: tooltip.as_deref()];
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_tray(
    tooltip: *const c_char,
    icon: *const c_char,
    menu: *const c_char,
) -> i32 {
    if super::super::is_quitting() {
        return 0;
    }
    let activation = TRAY_ACTIVATION.with_borrow(|activation| activation.enabled);
    let mut item = TRAY.with(|slot| *slot.borrow());
    if item.is_null() {
        let bar: *mut AnyObject = msg_send![class!(NSStatusBar), systemStatusBar];
        item = msg_send![bar, statusItemWithLength: -1.0f64];
        if item.is_null() {
            return 0;
        }
        if activation {
            let button: *mut AnyObject = msg_send![item, button];
            if button.is_null() {
                let _: () = msg_send![bar, removeStatusItem: item];
                return 0;
            }
            configure_tray_button(item, button);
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
    if activation {
        let (old, tracking) = TRAY_ACTIVATION.with_borrow_mut(|activation| {
            let old = std::mem::replace(&mut activation.menu, Retained::from_raw(menu));
            (old, activation.tracking.clone())
        });
        drop(old);
        // Item tags belong to this version of the managed menu. Dismiss an
        // older popup before a selection could address the replacement.
        if let Some(tracking) = tracking {
            let _: () = msg_send![&*tracking, cancelTracking];
        }
    } else {
        let _: () = msg_send![item, setMenu: menu];
        let _: () = msg_send![menu, release];
    }
    let _: () = msg_send![item, release];
    1
}
pub(super) unsafe fn remove_tray() {
    let item = TRAY.with(|slot| slot.replace(ptr::null_mut()));
    let activation = TRAY_ACTIVATION.with_borrow_mut(std::mem::take);
    if !item.is_null() {
        if activation.enabled {
            let button: *mut AnyObject = msg_send![item, button];
            let _: () = msg_send![button, setTarget: ptr::null_mut::<AnyObject>()];
            let _: () = msg_send![button, setAction: None::<objc2::runtime::Sel>];
            if let Some(menu) = &activation.tracking {
                let _: () = msg_send![&**menu, cancelTracking];
            }
        }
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

#[cfg(feature = "native-probes")]
unsafe fn application_roles_probe() {
    let rows = c"0\t2\t0\t\tApplication\n1\t80\t0\t\tAbout\n1\t144\t0\t\tHide\n1\t208\t0\t\tHide Others\n1\t272\t0\t\tShow All\n1\t400\t0\t\tUnknown role\n1\t336\t0\t\tConfigured About\n1\t0\t0\t\tCustom";
    let app = super::super::app::application();
    let command = NSEventModifierFlags::Command;
    let expected = [
        (sel!(orderFrontStandardAboutPanel:), c"", NSEventModifierFlags::empty()),
        (sel!(hide:), c"h", command),
        (sel!(hideOtherApplications:), c"h", command | NSEventModifierFlags::Option),
        (sel!(unhideAllApplications:), c"", NSEventModifierFlags::empty()),
    ];
    for (window, kind) in [(1, SP_MENU), (1, SP_CONTEXT), (0, SP_MENU)] {
        let menu = Retained::from_raw(build_menu(window, rows.as_ptr(), kind)).expect("native menu");
        let root: *mut AnyObject = msg_send![&*menu, itemAtIndex: 0isize];
        let group: *mut AnyObject = msg_send![root, submenu];
        let count: isize = msg_send![group, numberOfItems];
        assert_eq!(count, 7);
        for (index, (action, key, modifiers)) in expected.iter().enumerate() {
            let item: *mut AnyObject = msg_send![group, itemAtIndex: index as isize];
            let actual: Option<objc2::runtime::Sel> = msg_send![item, action];
            let target: *mut AnyObject = msg_send![item, target];
            let tag: isize = msg_send![item, tag];
            let enabled: Bool = msg_send![item, isEnabled];
            let shortcut: *mut AnyObject = msg_send![item, keyEquivalent];
            let shortcut: *const c_char = msg_send![shortcut, UTF8String];
            let mask: NSEventModifierFlags = msg_send![item, keyEquivalentModifierMask];
            assert_eq!(actual, Some(*action));
            assert_eq!(target, app);
            assert_eq!(tag, index as isize + 1);
            assert!(enabled.as_bool());
            assert!(!shortcut.is_null());
            assert_eq!(CStr::from_ptr(shortcut), *key);
            assert_eq!(mask, *modifiers);
        }
        let unknown: *mut AnyObject = msg_send![group, itemAtIndex: 4isize];
        let enabled: Bool = msg_send![unknown, isEnabled];
        let action: Option<objc2::runtime::Sel> = msg_send![unknown, action];
        assert!(!enabled.as_bool() && action.is_none());
        for index in [5isize, 6] {
            let custom: *mut AnyObject = msg_send![group, itemAtIndex: index];
            let action: Option<objc2::runtime::Sel> = msg_send![custom, action];
            let enabled: Bool = msg_send![custom, isEnabled];
            let target: *mut AnyObject = msg_send![custom, target];
            let tag: isize = msg_send![custom, tag];
            assert_ne!(target, app);
            assert!(!target.is_null() && enabled.as_bool());
            assert_eq!(action, Some(sel!(click:)));
            assert_eq!(tag, index + 1);
        }
    }
    println!("PASS: AppKit application menu roles, targets, shortcuts and stable command indexes");
}

#[cfg(feature = "native-probes")]
unsafe fn section_header_probe() {
    let items = c"0\t2\t0\t\tTools\n1\t48\t0\t\tEditing\n1\t0\t8\tt\tRun";
    for kind in [SP_MENU, SP_CONTEXT] {
        let menu = Retained::from_raw(build_menu(1, items.as_ptr(), kind)).expect("native menu");
        let root: *mut AnyObject = msg_send![&*menu, itemAtIndex: 0isize];
        let group: *mut AnyObject = msg_send![root, submenu];
        let count: isize = msg_send![group, numberOfItems];
        assert_eq!(count, 2);
        let header: *mut AnyObject = msg_send![group, itemAtIndex: 0isize];
        let title: *mut AnyObject = msg_send![header, title];
        let title: *const c_char = msg_send![title, UTF8String];
        assert!(!title.is_null(), "native section title is missing");
        assert_eq!(CStr::from_ptr(title), c"Editing");
        let action: Option<objc2::runtime::Sel> = msg_send![header, action];
        let key: *mut AnyObject = msg_send![header, keyEquivalent];
        let key_length: usize = msg_send![key, length];
        assert!(action.is_none());
        assert_eq!(key_length, 0);
        if objc2::available!(macos = 14.0) {
            let native: Bool = msg_send![header, isSectionHeader];
            assert!(native.as_bool());
        } else {
            let enabled: Bool = msg_send![header, isEnabled];
            assert!(!enabled.as_bool());
        }
        let command: *mut AnyObject = msg_send![group, itemAtIndex: 1isize];
        let tag: isize = msg_send![command, tag];
        let action: Option<objc2::runtime::Sel> = msg_send![command, action];
        assert_eq!(tag, 2);
        assert_eq!(action, Some(sel!(click:)));
    }
    println!("PASS: AppKit menu section header, command isolation and nested indexes");
}

#[cfg(feature = "native-probes")]
pub(in crate::macos) unsafe fn tray_activation_probe() {
    use super::super::EVENTS;
    use std::sync::atomic::Ordering;

    thread_local! {
        static OBSERVED: RefCell<Vec<(i32, i32, CString, bool)>> = const { RefCell::new(Vec::new()) };
    }

    unsafe extern "C" fn capture(
        id: i32,
        kind: i32,
        value: *const c_char,
        source: *const c_char,
    ) -> i32 {
        if matches!(kind, SP_TRAY_ACTIVATED | SP_MENU) && !value.is_null() {
            OBSERVED.with_borrow_mut(|events| {
                events.push((id, kind, CStr::from_ptr(value).to_owned(), source.is_null()));
            });
        }
        0
    }

    struct RestoreEvents(*mut ());
    impl Drop for RestoreEvents {
        fn drop(&mut self) {
            EVENTS.store(self.0, Ordering::Release);
        }
    }

    application_roles_probe();
    section_header_probe();
    let _events = RestoreEvents(EVENTS.swap(capture as *mut (), Ordering::AcqRel));
    let tray = || TRAY.with_borrow(|item| Retained::retain(*item)).expect("native status item");
    let label = c"Sharpite tray activation probe";
    assert_eq!(sp_tray(label.as_ptr(), ptr::null(), c"Default".as_ptr()), 1);
    {
        let item = tray();
        let menu: *mut AnyObject = msg_send![&*item, menu];
        assert!(!menu.is_null(), "default AppKit menu is missing");
        assert_eq!(sp_tray_activation(1), 0);
    }
    remove_tray();

    assert_eq!(sp_tray_activation(1), 1);
    assert_eq!(sp_tray(label.as_ptr(), ptr::null(), c"Original".as_ptr()), 1);
    let item = tray();
    let menu: *mut AnyObject = msg_send![&*item, menu];
    assert!(menu.is_null(), "opt-in assigned a default AppKit menu");
    let button: *mut AnyObject = msg_send![&*item, button];
    let button = Retained::retain(button).expect("native status button");
    let original_menu = TRAY_ACTIVATION
        .with_borrow(|activation| activation.menu.clone())
        .unwrap();
    assert_eq!(sp_tray_tooltip(c"Updated tray text".as_ptr()), 1);
    let updated_tooltip: *mut NSString = msg_send![&*button, toolTip];
    assert!(!updated_tooltip.is_null());
    assert_eq!((*updated_tooltip).to_string(), "Updated tray text");
    assert_eq!(
        TRAY_ACTIVATION.with_borrow(|activation| activation.menu.as_ref().map(Retained::as_ptr)),
        Some(Retained::as_ptr(&original_menu))
    );
    assert_eq!(sp_tray_tooltip(c"".as_ptr()), 1);
    let cleared_tooltip: *mut NSString = msg_send![&*button, toolTip];
    assert!(cleared_tooltip.is_null());
    let action: Option<objc2::runtime::Sel> = msg_send![&*button, action];
    let target: *mut AnyObject = msg_send![&*button, target];
    assert_eq!(action, Some(sel!(activateTray:)));
    assert!(!target.is_null());

    // Seed AppKit's current event with an app-local event so the native
    // target/action call has the same source information as an assistive
    // invocation without a corresponding input event.
    let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
    let fixture_event: *mut AnyObject = msg_send![class!(NSEvent),
        otherEventWithType: NSEventType::ApplicationDefined,
        location: NSPoint::new(0.0, 0.0), modifierFlags: NSEventModifierFlags::empty(),
        timestamp: 0.0f64, windowNumber: 0isize, context: ptr::null_mut::<AnyObject>(),
        subtype: 0i16, data1: 44isize, data2: 0isize
    ];
    assert!(!fixture_event.is_null());
    let _: () = msg_send![app, postEvent: fixture_event, atStart: Bool::YES];
    let deadline: *mut AnyObject = msg_send![class!(NSDate), dateWithTimeIntervalSinceNow: 1.0f64];
    let dequeued: *mut AnyObject = msg_send![app,
        nextEventMatchingMask: NSEventMask::ApplicationDefined, untilDate: deadline,
        inMode: objc2_foundation::NSDefaultRunLoopMode, dequeue: Bool::YES
    ];
    assert!(!dequeued.is_null(), "AppKit did not dequeue the fixture event");
    let data: isize = msg_send![dequeued, data1];
    assert_eq!(data, 44);
    let delivered: Bool = msg_send![&*button, sendAction: action, to: target];
    assert!(delivered.as_bool());

    assert_eq!(
        sp_tray(label.as_ptr(), ptr::null(), c"Replacement\nSecond item".as_ptr()),
        1
    );
    assert_eq!(&*tray() as *const AnyObject, &*item as *const AnyObject);
    let current_action: Option<objc2::runtime::Sel> = msg_send![&*button, action];
    assert_eq!(current_action, action);
    let replacement = TRAY_ACTIVATION.with_borrow(|activation| {
        activation.menu.clone().expect("replacement tray menu")
    });
    let count: isize = msg_send![&*replacement, numberOfItems];
    assert_eq!(count, 2);
    let _: () = msg_send![&*replacement, performActionForItemAtIndex: 1isize];
    assert_eq!(
        OBSERVED.with_borrow_mut(std::mem::take),
        [
            (0, SP_TRAY_ACTIVATED, c"unknown".to_owned(), true),
            (0, SP_MENU, c"1".to_owned(), true)
        ]
    );

    remove_tray();
    let action: Option<objc2::runtime::Sel> = msg_send![&*button, action];
    let target: *mut AnyObject = msg_send![&*button, target];
    assert!(action.is_none());
    assert!(target.is_null());
    assert!(TRAY.with_borrow(|item| item.is_null()));
    assert!(!TRAY_ACTIVATION.with_borrow(|activation| activation.enabled));
    println!("PASS: macOS default tray menu, native opt-in action, updated menu selection and tray cleanup");
}
