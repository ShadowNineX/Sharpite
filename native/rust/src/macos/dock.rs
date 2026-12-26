//! Dock menu, icon progress and application-delegate forwarding.
use super::{app, emit, is_quitting};
use crate::abi::{SP_APP_ACTION, SP_OPEN_URL, SP_PROGRESS, SP_PROGRESS_ERROR, SP_PROGRESS_PAUSED};
use block2::RcBlock;
use objc2::{
    class, msg_send,
    runtime::{AnyClass, AnyObject, AnyProtocol, Bool, ClassBuilder, Sel},
    sel,
};
use objc2_foundation::{NSPoint, NSRange, NSRect, NSSize, NSString};
use std::cell::RefCell;
use std::collections::HashSet;
use std::ffi::{c_char, CStr};
use std::ptr;
use std::sync::OnceLock;

#[link(name = "objc")]
extern "C" {
    fn objc_retain(value: *mut AnyObject) -> *mut AnyObject;
    fn objc_release(value: *mut AnyObject);
    fn objc_initWeak(location: *mut *mut AnyObject, value: *mut AnyObject) -> *mut AnyObject;
    fn objc_loadWeakRetained(location: *mut *mut AnyObject) -> *mut AnyObject;
    fn objc_destroyWeak(location: *mut *mut AnyObject);
}

struct WeakPrevious(Box<*mut AnyObject>);
impl Drop for WeakPrevious {
    fn drop(&mut self) {
        unsafe {
            objc_destroyWeak(&mut *self.0);
        }
    }
}
struct Held(*mut AnyObject);
impl Drop for Held {
    fn drop(&mut self) {
        unsafe {
            objc_release(self.0);
        }
    }
}
#[derive(Default)]
struct Dock {
    previous: Option<WeakPrevious>,
    delegate: *mut AnyObject,
    menu: *mut AnyObject,
    view: *mut AnyObject,
    previous_view: *mut AnyObject,
    timer: *mut AnyObject,
    progress: i32,
    state: i32,
    phase: f64,
}
thread_local! { static DOCK: RefCell<Dock> = RefCell::new(Dock::default()); }

unsafe fn previous() -> Option<Held> {
    DOCK.with(|dock| {
        let mut dock = dock.borrow_mut();
        let slot = dock.previous.as_mut()?;
        let value = objc_loadWeakRetained(&mut *slot.0);
        (!value.is_null()).then_some(Held(value))
    })
}
unsafe fn responds(object: *mut AnyObject, selector: Sel) -> bool {
    if object.is_null() {
        return false;
    }
    let value: Bool = msg_send![object, respondsToSelector: selector];
    value.as_bool()
}

unsafe extern "C-unwind" fn dock_menu(
    _: &AnyObject,
    _: Sel,
    sender: *mut AnyObject,
) -> *mut AnyObject {
    let menu = DOCK.with(|dock| dock.borrow().menu);
    if !menu.is_null() {
        return menu;
    }
    if let Some(previous) = previous() {
        if responds(previous.0, sel!(applicationDockMenu:)) {
            return msg_send![previous.0, applicationDockMenu: sender];
        }
    }
    ptr::null_mut()
}

unsafe extern "C-unwind" fn open_files(
    _: &AnyObject,
    cmd: Sel,
    sender: *mut AnyObject,
    paths: *mut AnyObject,
) {
    let mut accepted = false;
    if !is_quitting() && !paths.is_null() {
        let count: usize = msg_send![paths, count];
        for i in 0..count {
            let path: *mut AnyObject = msg_send![paths, objectAtIndex: i];
            let absolute: Bool = msg_send![path, isAbsolutePath];
            let length: usize = msg_send![path, length];
            if absolute.as_bool() && length <= 65536 {
                let url: *mut AnyObject = msg_send![class!(NSURL), fileURLWithPath: path];
                let text: *mut AnyObject = msg_send![url, absoluteString];
                let bytes: *const c_char = msg_send![text, UTF8String];
                if emit(0, SP_OPEN_URL, bytes, ptr::null()) != 0 {
                    accepted = true;
                }
            }
        }
    }
    if !accepted {
        if let Some(previous) = previous() {
            if responds(previous.0, cmd) {
                let _: () = msg_send![previous.0, application: sender, openFiles: paths];
                return;
            }
        }
    }
    let _: () = msg_send![sender, replyToOpenOrPrint: if accepted { 0usize } else { 2usize }];
}

unsafe extern "C-unwind" fn action(_: &AnyObject, _: Sel, item: *mut AnyObject) {
    if is_quitting() {
        return;
    }
    let value: *mut AnyObject = msg_send![item, representedObject];
    let bytes: *const c_char = if value.is_null() {
        ptr::null()
    } else {
        msg_send![value, UTF8String]
    };
    emit(0, SP_APP_ACTION, bytes, ptr::null());
}
unsafe extern "C-unwind" fn responds_to(this: &AnyObject, _: Sel, selector: Sel) -> Bool {
    let own: Bool = msg_send![super(this, class!(NSObject)), respondsToSelector: selector];
    if own.as_bool() {
        return Bool::YES;
    }
    Bool::new(previous().is_some_and(|p| responds(p.0, selector)))
}
unsafe extern "C-unwind" fn forwarding(this: &AnyObject, _: Sel, selector: Sel) -> *mut AnyObject {
    if let Some(previous) = previous() {
        if responds(previous.0, selector) {
            // Return an autoreleased +0 reference, as required by forwardingTargetForSelector:.
            let value: *mut AnyObject = msg_send![previous.0, autorelease];
            std::mem::forget(previous);
            return value;
        }
    }
    msg_send![super(this, class!(NSObject)), forwardingTargetForSelector: selector]
}

fn delegate_class() -> &'static AnyClass {
    static CLASS: OnceLock<&'static AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut builder = ClassBuilder::new(c"SharpiteRustDockDelegate", class!(NSObject)).unwrap();
        if let Some(protocol) = AnyProtocol::get(c"NSApplicationDelegate") {
            builder.add_protocol(protocol);
        }
        unsafe {
            builder.add_method(
                sel!(applicationDockMenu:),
                dock_menu as unsafe extern "C-unwind" fn(_, _, _) -> _,
            );
            builder.add_method(
                sel!(application:openFiles:),
                open_files as unsafe extern "C-unwind" fn(_, _, _, _),
            );
            builder.add_method(
                sel!(action:),
                action as unsafe extern "C-unwind" fn(_, _, _),
            );
            builder.add_method(
                sel!(respondsToSelector:),
                responds_to as unsafe extern "C-unwind" fn(_, _, _) -> _,
            );
            builder.add_method(
                sel!(forwardingTargetForSelector:),
                forwarding as unsafe extern "C-unwind" fn(_, _, _) -> _,
            );
        }
        builder.register()
    })
}

unsafe extern "C-unwind" fn draw(this: &AnyObject, _: Sel, _: NSRect) {
    let (progress, state, phase) = DOCK.with(|dock| {
        let dock = dock.borrow();
        (dock.progress, dock.state, dock.phase)
    });
    let app = app::application();
    let icon: *mut AnyObject = msg_send![app, applicationIconImage];
    let bounds: NSRect = msg_send![this, bounds];
    if !icon.is_null() {
        let _: () = msg_send![icon, drawInRect: bounds];
    }
    let mut bar = NSRect::new(
        NSPoint::new(bounds.size.width * 0.1, bounds.size.height * 0.08),
        NSSize::new(bounds.size.width * 0.8, bounds.size.height * 0.1),
    );
    let dark: *mut AnyObject = msg_send![class!(NSColor), colorWithWhite: 0.0f64, alpha: 0.75f64];
    let _: () = msg_send![dark, setFill];
    let path: *mut AnyObject = msg_send![class!(NSBezierPath), bezierPathWithRoundedRect: bar,
        xRadius: bar.size.height / 2.0, yRadius: bar.size.height / 2.0];
    let _: () = msg_send![path, fill];
    bar.origin.x += 2.0;
    bar.origin.y += 2.0;
    bar.size.width -= 4.0;
    bar.size.height -= 4.0;
    if progress < 0 {
        let width = bar.size.width;
        bar.size.width *= 0.35;
        bar.origin.x += (width - bar.size.width) * phase;
    } else {
        bar.size.width *= progress as f64 / 100.0;
    }
    let color: *mut AnyObject = match state {
        2 => msg_send![class!(NSColor), systemRedColor],
        1 => msg_send![class!(NSColor), systemOrangeColor],
        _ => msg_send![class!(NSColor), systemBlueColor],
    };
    let _: () = msg_send![color, setFill];
    let path: *mut AnyObject = msg_send![class!(NSBezierPath), bezierPathWithRoundedRect: bar,
        xRadius: bar.size.height / 2.0, yRadius: bar.size.height / 2.0];
    let _: () = msg_send![path, fill];
}

fn view_class() -> &'static AnyClass {
    static CLASS: OnceLock<&'static AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut builder = ClassBuilder::new(c"SharpiteRustDockView", class!(NSView)).unwrap();
        unsafe {
            builder.add_method(
                sel!(drawRect:),
                draw as unsafe extern "C-unwind" fn(_, _, _),
            );
        }
        builder.register()
    })
}

pub(super) unsafe fn setup() {
    if DOCK.with(|dock| !dock.borrow().delegate.is_null()) {
        return;
    }
    let app = app::application();
    if app.is_null() {
        return;
    }
    let previous: *mut AnyObject = msg_send![app, delegate];
    let mut weak = WeakPrevious(Box::new(ptr::null_mut()));
    objc_initWeak(&mut *weak.0, previous);
    let delegate: *mut AnyObject = msg_send![delegate_class(), new];
    DOCK.with(|dock| {
        let mut dock = dock.borrow_mut();
        dock.previous = Some(weak);
        dock.delegate = delegate;
    });
    let _: () = msg_send![app, setDelegate: delegate];
}

unsafe fn stop_timer() {
    let timer = DOCK.with(|dock| std::mem::replace(&mut dock.borrow_mut().timer, ptr::null_mut()));
    if !timer.is_null() {
        let _: () = msg_send![timer, invalidate];
        objc_release(timer);
    }
}

unsafe fn dock_tile() -> *mut AnyObject {
    let app = app::application();
    if app.is_null() {
        ptr::null_mut()
    } else {
        msg_send![app, dockTile]
    }
}

unsafe fn restore_view() {
    let (view, previous) = DOCK.with(|dock| {
        let mut dock = dock.borrow_mut();
        (
            std::mem::replace(&mut dock.view, ptr::null_mut()),
            std::mem::replace(&mut dock.previous_view, ptr::null_mut()),
        )
    });
    if view.is_null() {
        return;
    }
    let tile = dock_tile();
    if !tile.is_null() {
        let _: () = msg_send![tile, setContentView: previous];
        let _: () = msg_send![tile, display];
    }
    if !previous.is_null() {
        objc_release(previous);
    }
    objc_release(view);
}

pub(super) unsafe fn shutdown() {
    stop_timer();
    restore_view();
    let app = app::application();
    let delegate = DOCK.with(|dock| dock.borrow().delegate);
    if !app.is_null() && !delegate.is_null() {
        let current: *mut AnyObject = msg_send![app, delegate];
        if current == delegate {
            let old = previous();
            let target = old.as_ref().map_or(ptr::null_mut(), |p| p.0);
            let _: () = msg_send![app, setDelegate: target];
        }
    }
    let old = DOCK.with(|dock| std::mem::take(&mut *dock.borrow_mut()));
    if !old.menu.is_null() {
        objc_release(old.menu);
    }
    if !old.delegate.is_null() {
        objc_release(old.delegate);
    }
}

fn parse_actions(text: &str) -> Option<Vec<(&str, &str)>> {
    if text.is_empty() {
        return Some(Vec::new());
    }
    let mut ids = HashSet::new();
    let mut result = Vec::new();
    for line in text.split('\n') {
        if result.len() >= 10 {
            return None;
        }
        let (id, title) = line.split_once('\t')?;
        if title.contains('\t')
            || id.is_empty()
            || id.len() > 64
            || !id
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-')
            || title.is_empty()
            || title.encode_utf16().count() > 128
            || !ids.insert(id)
        {
            return None;
        }
        result.push((id, title));
    }
    Some(result)
}

pub(in crate::macos) unsafe fn set_actions(text: *const c_char) -> i32 {
    let input = if text.is_null() {
        ""
    } else {
        match CStr::from_ptr(text).to_str() {
            Ok(value) => value,
            Err(_) => return 0,
        }
    };
    let Some(actions) = parse_actions(input) else {
        return 0;
    };
    let control: *mut AnyObject = msg_send![class!(NSCharacterSet), controlCharacterSet];
    let whitespace: *mut AnyObject =
        msg_send![class!(NSCharacterSet), whitespaceAndNewlineCharacterSet];
    for (_, title) in &actions {
        let title = NSString::from_str(title);
        let range: NSRange = msg_send![&*title, rangeOfCharacterFromSet: control];
        let trimmed: *mut AnyObject =
            msg_send![&*title, stringByTrimmingCharactersInSet: whitespace];
        let equal: Bool = msg_send![&*title, isEqualToString: trimmed];
        if range.location != isize::MAX as usize || !equal.as_bool() {
            return 0;
        }
    }
    let delegate = DOCK.with(|dock| dock.borrow().delegate);
    let menu: *mut AnyObject = if actions.is_empty() {
        ptr::null_mut()
    } else {
        let menu: *mut AnyObject = msg_send![class!(NSMenu), new];
        let blank = NSString::from_str("");
        for (id, title) in actions {
            let id = NSString::from_str(id);
            let title = NSString::from_str(title);
            let item: *mut AnyObject = msg_send![class!(NSMenuItem), alloc];
            let item: *mut AnyObject = msg_send![item, initWithTitle: &*title, action: sel!(action:), keyEquivalent: &*blank];
            let _: () = msg_send![item, setTarget: delegate];
            let _: () = msg_send![item, setRepresentedObject: &*id];
            let _: () = msg_send![menu, addItem: item];
            objc_release(item);
        }
        menu
    };
    let previous = DOCK.with(|dock| std::mem::replace(&mut dock.borrow_mut().menu, menu));
    if !previous.is_null() {
        objc_release(previous);
    }
    1
}

unsafe fn refresh() {
    let view = DOCK.with(|dock| {
        let view = dock.borrow().view;
        if view.is_null() {
            view
        } else {
            objc_retain(view)
        }
    });
    if view.is_null() {
        return;
    }
    let _: () = msg_send![view, setNeedsDisplay: Bool::YES];
    let tile = dock_tile();
    if !tile.is_null() {
        let _: () = msg_send![tile, display];
    }
    objc_release(view);
}

unsafe fn tick() {
    let active = DOCK.with(|dock| {
        let mut dock = dock.borrow_mut();
        if dock.timer.is_null() {
            return false;
        }
        dock.phase += 0.025;
        if dock.phase > 1.0 {
            dock.phase = 0.0;
        }
        true
    });
    if active {
        refresh();
    }
}

pub(in crate::macos) unsafe fn set_progress(kind: i32, a: i32) -> i32 {
    if (kind == SP_PROGRESS && !(-2..=100).contains(&a))
        || (kind != SP_PROGRESS && !(0..=100).contains(&a))
        || !matches!(kind, SP_PROGRESS | SP_PROGRESS_PAUSED | SP_PROGRESS_ERROR)
    {
        return 0;
    }
    if kind == SP_PROGRESS && a == -1 {
        stop_timer();
        restore_view();
        return 1;
    }
    if DOCK.with(|dock| dock.borrow().view.is_null()) {
        let tile = dock_tile();
        if tile.is_null() {
            return 0;
        }
        let old: *mut AnyObject = msg_send![tile, contentView];
        let old = if old.is_null() { old } else { objc_retain(old) };
        let size: NSSize = msg_send![tile, size];
        let view: *mut AnyObject = msg_send![view_class(), alloc];
        let view: *mut AnyObject =
            msg_send![view, initWithFrame: NSRect::new(NSPoint::new(0.0, 0.0), size)];
        if view.is_null() {
            if !old.is_null() {
                objc_release(old);
            }
            return 0;
        }
        DOCK.with(|dock| {
            let mut dock = dock.borrow_mut();
            dock.previous_view = old;
            dock.view = view;
        });
        let _: () = msg_send![tile, setContentView: view];
    }
    DOCK.with(|dock| {
        let mut dock = dock.borrow_mut();
        dock.progress = a;
        dock.state = if kind == SP_PROGRESS_ERROR {
            2
        } else if kind == SP_PROGRESS_PAUSED {
            1
        } else {
            0
        };
    });
    if a == -2 && DOCK.with(|dock| dock.borrow().timer.is_null()) {
        let callback = RcBlock::new(|_: &AnyObject| unsafe {
            tick();
        });
        let timer: *mut AnyObject = msg_send![class!(NSTimer), scheduledTimerWithTimeInterval: 0.05f64,
            repeats: Bool::YES, block: &*callback];
        if timer.is_null() {
            return 0;
        }
        DOCK.with(|dock| dock.borrow_mut().timer = objc_retain(timer));
    } else if a != -2 {
        stop_timer();
    }
    refresh();
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validates_action_identifiers_and_limits() {
        assert_eq!(Some(vec![("open", "Open")]), parse_actions("open\tOpen"));
        assert!(parse_actions("same\tOne\nsame\tTwo").is_none());
        assert!(parse_actions("bad/id\tOpen").is_none());
        assert!(parse_actions("id\ttoo\tmany").is_none());
        assert!(parse_actions(&"id\tTitle\n".repeat(11)).is_none());
    }
}
