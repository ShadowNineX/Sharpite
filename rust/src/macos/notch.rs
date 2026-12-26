//! Nonactivating notch panel, confined to AppKit's main thread.
use crate::abi::SP_WINDOW_CHANGED;
use block2::RcBlock;
use objc2::{
    class, msg_send,
    runtime::{AnyClass, AnyObject, Bool, ClassBuilder, Sel},
    sel,
};
use objc2_foundation::{NSEdgeInsets, NSPoint, NSRect, NSSize, NSString};
use std::{
    cell::{Cell, RefCell},
    collections::HashMap,
    ptr,
    sync::OnceLock,
};
#[derive(Clone, Copy, Debug)]
struct Config {
    width: i32,
    height: i32,
    display: u32,
    animated: bool,
    duration: f64,
}
struct Active {
    config: Config,
    generation: u64,
    visible: bool,
    window: *mut AnyObject,
}
thread_local! {
 static PENDING:RefCell<HashMap<i32,Config>>=RefCell::new(HashMap::new());
 static ACTIVE:RefCell<HashMap<i32,Active>>=RefCell::new(HashMap::new());
 static GENERATION:Cell<u64>=const {Cell::new(0)};
}
fn next_generation() -> u64 {
    GENERATION.with(|g| {
        let n = g.get().wrapping_add(1);
        g.set(n);
        n
    })
}
fn valid(id: i32, width: i32, height: i32, animated: i32, duration: f64) -> bool {
    id > 0
        && (1..=32700).contains(&width)
        && (1..=32700).contains(&height)
        && (animated == 0 || animated == 1)
        && duration.is_finite()
        && duration > 0.0
        && duration <= 60.0
}
#[no_mangle]
pub unsafe extern "C" fn sp_notch_prepare(
    id: i32,
    width: i32,
    height: i32,
    display: u32,
    animated: i32,
    duration: f64,
) -> i32 {
    if !valid(id, width, height, animated, duration) || super::entry(id).is_some() {
        return 0;
    }
    PENDING.with(|p| {
        let mut p = p.borrow_mut();
        if p.contains_key(&id) {
            return 0;
        }
        p.insert(
            id,
            Config {
                width,
                height,
                display,
                animated: animated != 0,
                duration,
            },
        );
        1
    })
}
#[no_mangle]
pub unsafe extern "C" fn sp_notch_cancel(id: i32) {
    PENDING.with(|p| {
        p.borrow_mut().remove(&id);
    });
}
pub(super) fn prepared(id: i32) -> bool {
    PENDING.with(|p| p.borrow().contains_key(&id))
}
unsafe extern "C" fn yes(_: *mut AnyObject, _: Sel) -> Bool {
    Bool::YES
}
unsafe extern "C" fn no(_: *mut AnyObject, _: Sel) -> Bool {
    Bool::NO
}
unsafe extern "C" fn drag(_: *mut AnyObject, _: Sel, _: *mut AnyObject) {}
unsafe extern "C" fn entered(panel: *mut AnyObject, _: Sel, _: *mut AnyObject) {
    let visible: Bool = msg_send![panel, isVisible];
    if !visible.as_bool() {
        return;
    }
    let _: () = msg_send![panel, orderFrontRegardless];
    let _: () = msg_send![panel, makeKeyWindow];
    if let Some(owner) = super::owner(panel) {
        let _: Bool = msg_send![panel,makeFirstResponder: owner.view];
    }
}
unsafe extern "C" fn draw(view: *mut AnyObject, _: Sel, _: NSRect) {
    let bounds: NSRect = msg_send![view, bounds];
    let w = bounds.size.width;
    let h = bounds.size.height;
    let path: *mut AnyObject = msg_send![class!(NSBezierPath), bezierPath];
    let _: () = msg_send![path,moveToPoint: NSPoint::new(0.0,h)];
    let _: () = msg_send![path,lineToPoint: NSPoint::new(w,h)];
    let _: () = msg_send![path,curveToPoint: NSPoint::new(w-20.0,h-20.0),controlPoint1: NSPoint::new(w-11.6,h),controlPoint2: NSPoint::new(w-20.0,h-8.4)];
    let _: () = msg_send![path,lineToPoint: NSPoint::new(w-20.0,28.0)];
    let _: () = msg_send![path,curveToPoint: NSPoint::new(w-48.0,0.0),controlPoint1: NSPoint::new(w-20.0,12.6),controlPoint2: NSPoint::new(w-32.6,0.0)];
    let _: () = msg_send![path,lineToPoint: NSPoint::new(48.0,0.0)];
    let _: () = msg_send![path,curveToPoint: NSPoint::new(20.0,28.0),controlPoint1: NSPoint::new(32.6,0.0),controlPoint2: NSPoint::new(20.0,12.6)];
    let _: () = msg_send![path,lineToPoint: NSPoint::new(20.0,h-20.0)];
    let _: () = msg_send![path,curveToPoint: NSPoint::new(0.0,h),controlPoint1: NSPoint::new(20.0,h-8.4),controlPoint2: NSPoint::new(11.6,h)];
    let _: () = msg_send![path, closePath];
    let color: *mut AnyObject = msg_send![class!(NSColor), blackColor];
    let _: () = msg_send![color, setFill];
    let _: () = msg_send![path, fill];
}
unsafe fn panel_class() -> *const AnyClass {
    static CLASS: OnceLock<&'static AnyClass> = OnceLock::new();
    *CLASS.get_or_init(|| {
        let mut cls = ClassBuilder::new(c"SharpiteRustNotchPanel", class!(NSPanel)).unwrap();
        cls.add_method(
            sel!(canBecomeKeyWindow),
            yes as unsafe extern "C" fn(_, _) -> _,
        );
        cls.add_method(
            sel!(canBecomeMainWindow),
            no as unsafe extern "C" fn(_, _) -> _,
        );
        cls.add_method(
            sel!(performWindowDragWithEvent:),
            drag as unsafe extern "C" fn(_, _, _),
        );
        cls.add_method(
            sel!(mouseEntered:),
            entered as unsafe extern "C" fn(_, _, _),
        );
        cls.register()
    }) as *const AnyClass
}
unsafe fn background_class() -> *const AnyClass {
    static CLASS: OnceLock<&'static AnyClass> = OnceLock::new();
    *CLASS.get_or_init(|| {
        let mut cls = ClassBuilder::new(c"SharpiteRustNotchBackground", class!(NSView)).unwrap();
        cls.add_method(sel!(isOpaque), no as unsafe extern "C" fn(_, _) -> _);
        cls.add_method(sel!(drawRect:), draw as unsafe extern "C" fn(_, _, _));
        cls.register()
    }) as *const AnyClass
}
pub(super) unsafe fn create(id: i32, rect: NSRect) -> *mut AnyObject {
    let config = PENDING.with(|p| p.borrow_mut().remove(&id));
    let Some(config) = config else {
        return ptr::null_mut();
    };
    let panel: *mut AnyObject = msg_send![panel_class(), alloc];
    let panel: *mut AnyObject = msg_send![panel,initWithContentRect: rect, styleMask: 1usize << 7, backing: 2usize, defer: Bool::NO];
    if panel.is_null() {
        return panel;
    }
    let _: () = msg_send![panel,setFloatingPanel: Bool::YES];
    let _: () = msg_send![panel,setLevel: 101isize];
    let _: () = msg_send![panel,setCollectionBehavior: (1usize | (1<<4) | (1<<8) | (1<<6))];
    let _: () = msg_send![panel,setHasShadow: Bool::NO];
    let _: () = msg_send![panel,setMovable: Bool::NO];
    let _: () = msg_send![panel,setMovableByWindowBackground: Bool::NO];
    ACTIVE.with(|a| {
        a.borrow_mut().insert(
            id,
            Active {
                config,
                generation: next_generation(),
                visible: false,
                window: panel,
            },
        );
    });
    panel
}
unsafe fn target(window: *mut AnyObject, display: u32) -> NSRect {
    let mut frame: NSRect = msg_send![window, frame];
    let screens: *mut AnyObject = msg_send![class!(NSScreen), screens];
    let count: usize = msg_send![screens, count];
    let mut screen: *mut AnyObject = ptr::null_mut();
    if display != 0 {
        let key = NSString::from_str("NSScreenNumber");
        for i in 0..count {
            let s: *mut AnyObject = msg_send![screens,objectAtIndex:i];
            let description: *mut AnyObject = msg_send![s, deviceDescription];
            let number: *mut AnyObject = msg_send![description,objectForKey:&*key];
            let n: u32 = msg_send![number, unsignedIntValue];
            if n == display {
                screen = s;
                break;
            }
        }
    }
    if screen.is_null() {
        if count > 0 {
            screen = msg_send![screens,objectAtIndex:0usize];
        } else {
            screen = msg_send![class!(NSScreen), mainScreen];
        }
    }
    if screen.is_null() {
        return frame;
    }
    let full: NSRect = msg_send![screen, frame];
    let visible: NSRect = msg_send![screen, visibleFrame];
    let mut center = full.origin.x + full.size.width / 2.0;
    let mut camera = false;
    let supports: Bool = msg_send![screen,respondsToSelector:sel!(auxiliaryTopLeftArea)];
    if supports.as_bool() {
        let inset: NSEdgeInsets = msg_send![screen, safeAreaInsets];
        let left: NSRect = msg_send![screen, auxiliaryTopLeftArea];
        let right: NSRect = msg_send![screen, auxiliaryTopRightArea];
        if inset.top > 0.0
            && left.size.width > 0.0
            && left.size.height > 0.0
            && right.size.width > 0.0
            && right.size.height > 0.0
            && right.origin.x > left.origin.x + left.size.width
        {
            center = (left.origin.x + left.size.width + right.origin.x) / 2.0;
            camera = true;
        }
    }
    frame.origin.x = (center - frame.size.width / 2.0).round();
    let top = if camera {
        full.origin.y + full.size.height
    } else {
        visible.origin.y + visible.size.height
    };
    frame.origin.y = top - frame.size.height;
    frame
}
pub(super) unsafe fn attach(id: i32) {
    let Some(owner) = super::entry(id) else {
        return;
    };
    let config = ACTIVE.with(|a| a.borrow().get(&id).map(|a| a.config));
    let Some(config) = config else {
        return;
    };
    let old: *mut AnyObject = msg_send![owner.window, contentView];
    let bounds: NSRect = msg_send![old, bounds];
    let root: *mut AnyObject = msg_send![class!(NSView), alloc];
    let root: *mut AnyObject = msg_send![root,initWithFrame:bounds];
    let _: () = msg_send![owner.window,setContentView:root];
    let background: *mut AnyObject = msg_send![background_class(), alloc];
    let background: *mut AnyObject = msg_send![background,initWithFrame:bounds];
    let _: () = msg_send![background,setAutoresizingMask:18usize];
    let _: () = msg_send![root,addSubview:background];
    let _: () = msg_send![background, release];
    let frame = NSRect::new(
        NSPoint::new(30.0, 12.0),
        NSSize::new(config.width as f64, config.height as f64),
    );
    let _: () = msg_send![owner.view,setFrame:frame];
    let _: () = msg_send![owner.view,setAutoresizingMask:0usize];
    let _: () = msg_send![root,addSubview:owner.view];
    let tracking: *mut AnyObject = msg_send![class!(NSTrackingArea), alloc];
    let tracking: *mut AnyObject = msg_send![tracking,initWithRect:NSRect::new(NSPoint::new(0.0,0.0),NSSize::new(0.0,0.0)), options:(1usize | (1<<7) | (1<<9)), owner:owner.window, userInfo:ptr::null_mut::<AnyObject>()];
    let _: () = msg_send![root,addTrackingArea:tracking];
    let _: () = msg_send![tracking, release];
    let target = target(owner.window, config.display);
    let _: () = msg_send![owner.window,setFrame:target,display:Bool::NO];
    let _: () = msg_send![root, release];
}
pub(super) unsafe fn closed(id: i32) {
    ACTIVE.with(|a| {
        a.borrow_mut().remove(&id);
    });
    PENDING.with(|p| {
        p.borrow_mut().remove(&id);
    });
}
unsafe fn show_hide(id: i32, show: bool) -> i32 {
    if super::is_quitting() {
        return 0;
    }
    let Some(owner) = super::entry(id) else {
        return 0;
    };
    if !owner.notch {
        return 0;
    }
    let window = owner.window;
    let visible: Bool = msg_send![window, isVisible];
    let current = ACTIVE.with(|a| a.borrow().get(&id).map(|a| (a.config, a.visible)));
    let Some((config, was_visible)) = current else {
        return 0;
    };
    if show && was_visible {
        let _: () = msg_send![window, orderFrontRegardless];
        return 1;
    }
    if !show && !was_visible && !visible.as_bool() {
        return 1;
    }
    let generation = next_generation();
    ACTIVE.with(|a| {
        if let Some(a) = a.borrow_mut().get_mut(&id) {
            a.visible = show;
            a.generation = generation;
        }
    });
    let destination = target(window, config.display);
    if !config.animated {
        if show {
            let _: () = msg_send![window,setAlphaValue:1.0f64];
            let _: () = msg_send![window,setFrame:destination,display:Bool::NO];
            let _: () = msg_send![window, orderFrontRegardless];
        } else {
            let _: () = msg_send![window,orderOut:ptr::null_mut::<AnyObject>()];
            let _: () = msg_send![window,setFrame:destination,display:Bool::NO];
            let _: () = msg_send![window,setAlphaValue:1.0f64];
        }
        return 1;
    }
    let mut hidden = destination;
    hidden.origin.y = destination.origin.y + destination.size.height;
    if show {
        let _: () = msg_send![window,setFrame:hidden,display:Bool::NO];
        let _: () = msg_send![window,setAlphaValue:0.96f64];
        let _: () = msg_send![window, orderFrontRegardless];
    }
    let window_ptr = window as usize;
    let duration = if show {
        config.duration
    } else {
        config.duration * 2.0 / 3.0
    };
    let animations = RcBlock::new(move |context: *mut AnyObject| {
        let window = window_ptr as *mut AnyObject;
        let _: () = msg_send![context,setDuration:duration];
        let animator: *mut AnyObject = msg_send![window, animator];
        let _: () =
            msg_send![animator,setFrame:if show {destination}else{hidden},display:Bool::YES];
        let _: () = msg_send![animator,setAlphaValue:if show {1.0f64}else{0.9f64}];
    });
    let completion = RcBlock::new(move || {
        let same = ACTIVE.with(|a| {
            a.borrow().get(&id).is_some_and(|a| {
                a.generation == generation && a.visible == show && a.window as usize == window_ptr
            })
        });
        if !same {
            return;
        }
        let Some(owner) = super::entry(id) else {
            return;
        };
        if owner.window as usize != window_ptr {
            return;
        }
        let window = owner.window;
        if !show {
            let _: () = msg_send![window,orderOut:ptr::null_mut::<AnyObject>()];
        }
        let _: () = msg_send![window,setFrame:destination,display:Bool::NO];
        let _: () = msg_send![window,setAlphaValue:1.0f64];
        if !super::is_quitting() {
            super::emit(id, SP_WINDOW_CHANGED, ptr::null(), ptr::null());
        }
    });
    let _: () = msg_send![class!(NSAnimationContext),runAnimationGroup:&*animations,completionHandler:&*completion];
    1
}
#[no_mangle]
pub unsafe extern "C" fn sp_notch_show(id: i32) -> i32 {
    show_hide(id, true)
}
#[no_mangle]
pub unsafe extern "C" fn sp_notch_hide(id: i32) -> i32 {
    show_hide(id, false)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_invalid_and_preserves_pending_until_cancel() {
        unsafe {
            assert_eq!(sp_notch_prepare(0, 100, 100, 0, 1, 0.4), 0);
            assert_eq!(sp_notch_prepare(1, 0, 100, 0, 1, 0.4), 0);
            assert_eq!(sp_notch_prepare(1, 100, 100, 0, 2, 0.4), 0);
            assert_eq!(sp_notch_prepare(1, 100, 100, 0, 1, f64::NAN), 0);
            assert_eq!(sp_notch_prepare(123456, 100, 100, 0, 1, 0.4), 1);
            assert!(prepared(123456));
            assert_eq!(sp_notch_prepare(123456, 100, 100, 0, 1, 0.4), 0);
            sp_notch_cancel(123456);
            assert!(!prepared(123456));
        }
    }
    #[test]
    fn generations_advance_across_reuse() {
        let a = next_generation();
        let b = next_generation();
        assert_ne!(a, b);
    }
}
