//! Per-window dismissal for AppKit transients.
use super::{app, entry, is_initialized, is_quitting, owner, webview, WindowEntry};
use dispatch2::DispatchQueue;
use objc2::{msg_send, rc::Retained, runtime::AnyObject, MainThreadMarker};
use objc2_app_kit::{NSApplication, NSWindow};
use std::{
    cell::{Cell, RefCell},
    collections::{hash_map::Entry, HashMap, HashSet},
    rc::Rc,
};

const FOCUS_LOST: i32 = 1;
const ESCAPE: i32 = 2;

#[derive(Default)]
pub(super) struct Policy {
    flags: i32,
    sequence: Cell<u64>,
}

thread_local! {
    static PREPARED: RefCell<HashMap<i32, i32>> = RefCell::new(HashMap::new());
    static DISMISSAL_SEQUENCE: Cell<u64> = const { Cell::new(0) };
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_transient_hide_prepare(id: i32, flags: i32) -> i32 {
    if MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || id <= 0
        || !(1..=(FOCUS_LOST | ESCAPE)).contains(&flags)
        || entry(id).is_some()
    {
        return 0;
    }
    if flags & ESCAPE != 0 && !app::can_release_cursor_with_escape() {
        return -1;
    }
    PREPARED.with_borrow_mut(|policies| match policies.entry(id) {
        Entry::Vacant(slot) => {
            slot.insert(flags);
            1
        }
        Entry::Occupied(_) => 0,
    })
}

#[no_mangle]
pub extern "C" fn sp_mac_transient_hide_cancel(id: i32) {
    PREPARED.with_borrow_mut(|policies| {
        policies.remove(&id);
    });
}

impl Policy {
    pub(super) fn take_prepared(id: i32) -> Self {
        Self {
            flags: PREPARED
                .with_borrow_mut(|policies| policies.remove(&id))
                .unwrap_or_default(),
            ..Self::default()
        }
    }

    pub(super) fn cancel_focus_loss(&self) {
        self.sequence.set(0);
    }
}

unsafe fn window(w: &WindowEntry) -> &NSWindow {
    &*w.window.cast::<NSWindow>()
}

unsafe fn eligible(w: &WindowEntry) -> bool {
    if is_quitting() || w.fullscreen_transition.get() {
        return false;
    }
    let window = window(w);
    window.isVisible() && !window.isMiniaturized() && window.attachedSheet().is_none()
}

fn queue_focus_loss(w: &WindowEntry) {
    if w.dismissal.flags & FOCUS_LOST == 0 {
        return;
    }
    let id = w.id;
    let sequence = DISMISSAL_SEQUENCE.with(|counter| {
        let next = counter.get().wrapping_add(1).max(1);
        counter.set(next);
        next
    });
    w.dismissal.sequence.set(sequence);
    // Let AppKit finish switching key windows or attaching its own sheet.
    DispatchQueue::main().exec_async(move || unsafe { finish_focus_loss(id, sequence) });
}

pub(super) unsafe fn focus_lost(w: &WindowEntry) {
    queue_focus_loss(w);
    // The owner does not resign again when a child subsequently loses focus.
    for ancestor in ancestors(window(w)) {
        let native = Retained::as_ptr(&ancestor).cast_mut().cast::<AnyObject>();
        if let Some(owner) = owner(native).filter(|owner| owner.window == native) {
            queue_focus_loss(&owner);
        }
    }
}

unsafe fn finish_focus_loss(id: i32, sequence: u64) {
    let Some(mtm) = MainThreadMarker::new() else {
        return;
    };
    finish_focus_loss_with_key(id, sequence, || {
        NSApplication::sharedApplication(mtm).keyWindow()
    });
}

fn focus_belongs_to(owner: &NSWindow, key: Option<Retained<NSWindow>>) -> bool {
    key.is_some_and(|key| {
        std::ptr::eq(owner, &*key)
            || ancestors(&key).any(|ancestor| std::ptr::eq(owner, &*ancestor))
    })
}

fn ancestors(window: &NSWindow) -> impl Iterator<Item = Retained<NSWindow>> {
    const MAX_WINDOWS: usize = 256;
    let mut pending = Vec::new();
    pending.extend(window.parentWindow());
    pending.extend(window.sheetParent());
    let mut visited = HashSet::new();
    let start = std::ptr::from_ref(window);
    std::iter::from_fn(move || {
        while visited.len() < MAX_WINDOWS {
            let ancestor = pending.pop()?;
            let pointer = Retained::as_ptr(&ancestor);
            if pointer != start && visited.insert(pointer) {
                pending.extend(ancestor.parentWindow());
                pending.extend(ancestor.sheetParent());
                return Some(ancestor);
            }
        }
        None
    })
}

unsafe fn finish_focus_loss_with_key(
    id: i32,
    sequence: u64,
    key: impl FnOnce() -> Option<Retained<NSWindow>>,
) {
    let Some(w) = entry(id).filter(|w| w.dismissal.sequence.get() == sequence) else {
        return;
    };
    w.dismissal.cancel_focus_loss();
    if eligible(&w) && !window(&w).isKeyWindow() && !focus_belongs_to(window(&w), key()) {
        webview::sp_hide(id);
    }
}

pub(super) unsafe fn escape_target(
    event_window: *mut AnyObject,
    key_window: *mut AnyObject,
) -> Option<Rc<WindowEntry>> {
    if key_window.is_null() || event_window != key_window {
        return None;
    }
    let modal: *mut AnyObject = msg_send![app::application(), modalWindow];
    if !modal.is_null() {
        return None;
    }
    owner(key_window)
        .filter(|w| w.window == key_window && w.dismissal.flags & ESCAPE != 0 && eligible(w))
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::input_enabled;
    use objc2::{class, runtime::Bool};
    use objc2_app_kit::{NSEventModifierFlags, NSEventType};
    use objc2_foundation::{NSPoint, NSString};
    use std::{
        ptr::{null, null_mut},
        time::{Duration, Instant},
    };

    const PEER: i32 = 748;
    const ESCAPE_WINDOW: i32 = 749;
    const FOCUS_WINDOW: i32 = 750;
    const CHILD: i32 = 751;
    const GRANDCHILD: i32 = 752;
    assert_eq!(sp_mac_transient_hide_prepare(0, ESCAPE), 0);
    assert_eq!(sp_mac_transient_hide_prepare(PEER, 4), 0);
    assert_eq!(sp_mac_transient_hide_prepare(PEER, FOCUS_LOST | ESCAPE), 1);
    sp_mac_transient_hide_cancel(PEER);
    assert_eq!(sp_mac_transient_hide_prepare(ESCAPE_WINDOW, ESCAPE), 1);
    assert_eq!(sp_mac_transient_hide_prepare(ESCAPE_WINDOW, FOCUS_LOST), 0);
    assert_eq!(sp_mac_transient_hide_prepare(FOCUS_WINDOW, FOCUS_LOST), 1);

    let create = |id| {
        assert_eq!(
            webview::sp_create_window(
                id,
                c"Sharpite transient dismissal fixture".as_ptr(),
                300,
                180,
                c"about:blank".as_ptr(),
                null(),
                0,
                0,
                c"".as_ptr(),
                0,
            ),
            1
        );
        entry(id).expect("transient dismissal fixture window")
    };
    let peer = create(PEER);
    let escape = create(ESCAPE_WINDOW);
    let focus = create(FOCUS_WINDOW);
    let child = create(CHILD);
    let grandchild = create(GRANDCHILD);
    assert_eq!(sp_mac_transient_hide_prepare(ESCAPE_WINDOW, ESCAPE), 0);
    let key = |target: &WindowEntry, key_window, value, modifiers, repeat| {
        let chars = NSString::from_str(value);
        let event: *mut AnyObject = msg_send![class!(NSEvent), keyEventWithType: NSEventType::KeyDown,
            location: NSPoint::new(0.0, 0.0), modifierFlags: modifiers, timestamp: 0.0f64,
            windowNumber: window(target).windowNumber(), context: null_mut::<AnyObject>(),
            characters: &*chars, charactersIgnoringModifiers: &*chars, isARepeat: Bool::new(repeat),
            keyCode: 53u16];
        assert!(!event.is_null(), "fixture key event");
        app::handle_key_down(event, || key_window).is_null()
    };
    let none = NSEventModifierFlags::empty();
    assert!(!key(&peer, peer.window, "\u{1b}", none, false));
    assert!(!key(&escape, peer.window, "\u{1b}", none, false));
    assert!(!key(&escape, escape.window, "a", none, false));
    assert!(!key(
        &escape,
        escape.window,
        "\u{1b}",
        NSEventModifierFlags::Command,
        false
    ));
    assert!(!key(&escape, escape.window, "\u{1b}", none, true));
    assert!(window(&escape).isVisible());
    assert!(key(&escape, escape.window, "\u{1b}", none, false));
    assert!(!window(&escape).isVisible());
    assert!(entry(ESCAPE_WINDOW).is_some());

    // Order out and show without making the fixture the key window. Deliver the
    // owned notification directly even on a runner without keyboard focus.
    let order_without_focus = || {
        webview::sp_hide(FOCUS_WINDOW);
        window(&focus).orderFront(None);
        assert!(window(&focus).isVisible() && !window(&focus).isKeyWindow());
    };
    order_without_focus();
    let resign = |w: &WindowEntry| {
        let _: () = msg_send![w.delegate, windowDidResignKey: null_mut::<AnyObject>()];
    };
    resign(&peer);
    assert!(window(&peer).isVisible());
    assert_eq!(peer.dismissal.sequence.get(), 0);

    resign(&focus);
    let pending = focus.dismissal.sequence.get();
    assert_ne!(pending, 0);
    order_without_focus();
    finish_focus_loss(FOCUS_WINDOW, pending);
    assert!(window(&focus).isVisible(), "retired request hid the window");

    assert_eq!(input_enabled::sp_window_input_enabled(FOCUS_WINDOW, 0), 1);
    resign(&focus);
    finish_focus_loss(FOCUS_WINDOW, focus.dismissal.sequence.get());
    assert!(
        window(&focus).isVisible(),
        "a window lost visibility to its own sheet"
    );
    assert_eq!(input_enabled::sp_window_input_enabled(FOCUS_WINDOW, 1), 2);

    use crate::{abi::SP_OWNER, macos::window as native_window};
    order_without_focus();
    assert_eq!(
        native_window::sp_extra(CHILD, SP_OWNER, FOCUS_WINDOW, null()),
        1
    );
    assert_eq!(
        native_window::sp_extra(GRANDCHILD, SP_OWNER, CHILD, null()),
        1
    );
    for (previous, next) in [(&focus, &child), (&child, &grandchild)] {
        resign(previous);
        let scheduled = focus.dismissal.sequence.get();
        assert_ne!(
            scheduled, 0,
            "owner did not observe focus leaving its family member"
        );
        finish_focus_loss_with_key(FOCUS_WINDOW, scheduled, || {
            Retained::retain(next.window.cast::<NSWindow>())
        });
        assert!(
            window(&focus).isVisible(),
            "focus in an owned window hid its owner"
        );
        assert_eq!(child.dismissal.sequence.get(), 0);
    }
    resign(&grandchild);
    assert_ne!(
        focus.dismissal.sequence.get(),
        0,
        "nested child did not schedule its owner's check"
    );
    assert_eq!(grandchild.dismissal.sequence.get(), 0);
    finish_focus_loss_with_key(FOCUS_WINDOW, focus.dismissal.sequence.get(), || {
        Retained::retain(peer.window.cast::<NSWindow>())
    });
    assert!(
        !window(&focus).isVisible(),
        "focus in an unrelated peer did not dismiss the owner"
    );
    assert_eq!(native_window::sp_extra(GRANDCHILD, SP_OWNER, 0, null()), 1);
    assert_eq!(native_window::sp_extra(CHILD, SP_OWNER, 0, null()), 1);

    order_without_focus();
    resign(&focus);
    let deadline = Instant::now() + Duration::from_secs(3);
    while window(&focus).isVisible() {
        assert!(
            Instant::now() < deadline,
            "AppKit did not dismiss the resigned window"
        );
        let run_loop: *mut AnyObject = msg_send![class!(NSRunLoop), currentRunLoop];
        let until: *mut AnyObject =
            msg_send![class!(NSDate), dateWithTimeIntervalSinceNow: 0.01f64];
        let _: () = msg_send![run_loop, runUntilDate: until];
    }
    assert!(entry(FOCUS_WINDOW).is_some());
    assert!(window(&peer).isVisible());
    webview::sp_show(FOCUS_WINDOW);
    assert!(window(&focus).isVisible());
    webview::sp_show(ESCAPE_WINDOW);
    assert!(window(&escape).isVisible());
    for id in [GRANDCHILD, CHILD, FOCUS_WINDOW, ESCAPE_WINDOW, PEER] {
        webview::sp_close(id);
        assert!(entry(id).is_none());
    }
    println!("PASS: macOS transient Escape and focus-loss dismissal, owned-window and sheet isolation, and reopenable windows");
}
