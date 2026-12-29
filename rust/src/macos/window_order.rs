//! Native AppKit window levels for ordinary top-level windows.
use super::{entry, is_initialized, is_quitting, WindowEntry};
use objc2::{msg_send, runtime::AnyObject, MainThreadMarker};
use objc2_app_kit::{
    NSFloatingWindowLevel, NSMainMenuWindowLevel, NSModalPanelWindowLevel, NSNormalWindowLevel,
    NSPopUpMenuWindowLevel, NSScreenSaverWindowLevel, NSStatusWindowLevel,
    NSTornOffMenuWindowLevel, NSWindowStyleMask,
};
use std::{
    cell::RefCell,
    collections::{hash_map::Entry, HashMap},
};

#[cfg(feature = "native-probes")]
#[path = "window_level_probe.rs"]
mod level_probe;
#[cfg(feature = "native-probes")]
pub(super) use level_probe::probe as levels_probe;

const BELOW_NORMAL: isize = -1;

thread_local! {
    static PREPARED: RefCell<HashMap<i32, isize>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_window_level_prepare(id: i32, requested: i32) -> i32 {
    let selected = match requested {
        0 => NSNormalWindowLevel,
        1 => NSFloatingWindowLevel,
        2 => NSTornOffMenuWindowLevel,
        3 => NSModalPanelWindowLevel,
        4 => NSMainMenuWindowLevel,
        5 => NSStatusWindowLevel,
        6 => NSPopUpMenuWindowLevel,
        7 => NSScreenSaverWindowLevel,
        _ => return 0,
    };
    if MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || id <= 0
        || entry(id).is_some()
    {
        return 0;
    }
    PREPARED.with_borrow_mut(|policies| match policies.entry(id) {
        Entry::Vacant(slot) => {
            slot.insert(selected);
            1
        }
        Entry::Occupied(_) => 0,
    })
}

#[no_mangle]
pub extern "C" fn sp_mac_window_level_cancel(id: i32) {
    PREPARED.with_borrow_mut(|policies| policies.remove(&id));
}

pub(super) unsafe fn apply_prepared(id: i32, window: *mut AnyObject, notch: bool) -> bool {
    let Some(selected) = PREPARED.with_borrow_mut(|policies| policies.remove(&id)) else {
        return true;
    };
    if notch {
        return false;
    }
    let _: () = msg_send![window, setLevel: selected];
    level(window) == selected
}

unsafe fn level(window: *mut AnyObject) -> isize {
    msg_send![window, level]
}

pub(super) fn is_topmost(level: isize) -> bool {
    level == NSFloatingWindowLevel
}

unsafe fn set_level(w: &WindowEntry, selected: isize, enabled: bool) -> i32 {
    let before = level(w.window);
    let next = if enabled {
        selected
    } else if before == selected {
        NSNormalWindowLevel
    } else {
        before
    };
    if next != before {
        let _: () = msg_send![w.window, setLevel: next];
    }
    i32::from(
        !is_quitting()
            && entry(w.id).is_some_and(|current| current.window == w.window)
            && level(w.window) == next,
    )
}

pub(super) unsafe fn set_topmost(w: &WindowEntry, enabled: bool) -> i32 {
    set_level(w, NSFloatingWindowLevel, enabled)
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_keep_below(id: i32, value: i32) -> i32 {
    if !(-1..=1).contains(&value) || MainThreadMarker::new().is_none() || is_quitting() {
        return 0;
    }
    let Some(w) = entry(id).filter(|w| {
        !w.notch
            && !w.fullscreen_transition.get()
            && !w.simple_fullscreen.active()
            && !w.simple_fullscreen.changing()
    }) else {
        return 0;
    };
    let style: usize = msg_send![w.window, styleMask];
    let parent: *mut AnyObject = msg_send![w.window, parentWindow];
    if style & NSWindowStyleMask::FullScreen.0 != 0 || !parent.is_null() {
        return 0;
    }
    if value == -1 {
        return if level(w.window) == BELOW_NORMAL {
            2
        } else {
            1
        };
    }
    set_level(&w, BELOW_NORMAL, value == 1)
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::{webview, window};
    use crate::abi::{SP_OWNER, SP_TOPMOST};
    use objc2::{class, runtime::Bool};
    use objc2_foundation::{NSPoint, NSRect};
    use std::{
        ptr::null,
        time::{Duration, Instant},
    };

    const ID: i32 = 732;
    const PEER: i32 = 733;
    let create = |id| {
        assert_eq!(
            webview::sp_create_window(
                id,
                c"Window order fixture".as_ptr(),
                300,
                180,
                c"about:blank".as_ptr(),
                null(),
                0,
                0,
                c"".as_ptr(),
                0
            ),
            1
        );
        entry(id).expect("window order fixture")
    };
    assert_eq!(sp_window_keep_below(ID, -1), 0);
    let target = create(ID);
    let peer = create(PEER);
    let window = target.window;
    let other = peer.window;
    assert_eq!(sp_window_keep_below(ID, 2), 0);
    assert_eq!(sp_window_keep_below(ID, -1), 1);
    assert_eq!(window::sp_extra(ID, SP_OWNER, PEER, null()), 1);
    assert_eq!(sp_window_keep_below(ID, 1), 0);
    assert_eq!(window::sp_extra(ID, SP_OWNER, 0, null()), 1);
    target.fullscreen_transition.set(true);
    assert_eq!(sp_window_keep_below(ID, 1), 0);
    assert_eq!(level(window), NSNormalWindowLevel);
    target.fullscreen_transition.set(false);

    let _: () = msg_send![window, center];
    let frame: NSRect = msg_send![window, frame];
    let _: () = msg_send![other, setFrame: frame, display: Bool::NO];
    webview::sp_hide(ID);
    assert_eq!(sp_window_keep_below(ID, 1), 1);
    let visible: Bool = msg_send![window, isVisible];
    assert!(
        !visible.as_bool(),
        "level changes must not show a hidden window"
    );
    assert_eq!(level(window), BELOW_NORMAL);
    assert_eq!(sp_window_keep_below(ID, -1), 2);

    let _: () = msg_send![other, orderFrontRegardless];
    let _: () = msg_send![window, orderFrontRegardless];
    let number: isize = msg_send![window, windowNumber];
    let other_number: isize = msg_send![other, windowNumber];
    assert!(number > 0 && other_number > 0 && number != other_number);
    let point = NSPoint::new(
        frame.origin.x + frame.size.width * 0.5,
        frame.origin.y + frame.size.height * 0.5,
    );
    let order_at_point = |expected| {
        let deadline = Instant::now() + Duration::from_secs(3);
        loop {
            // The host can put unrelated windows over this point. Walk the hit
            // stack and require both of our windows in their expected order.
            let mut below = 0isize;
            let mut observed = [0; 2];
            let mut count = 0;
            for _ in 0..256 {
                let hit: isize = msg_send![class!(NSWindow), windowNumberAtPoint: point,
                    belowWindowWithWindowNumber: below];
                if hit <= 0 || hit == below {
                    break;
                }
                if hit == number || hit == other_number {
                    observed[count] = hit;
                    count += 1;
                    if count == observed.len() {
                        break;
                    }
                }
                below = hit;
            }
            if observed == expected {
                break;
            }
            assert!(
                Instant::now() < deadline,
                "Window Server hit test expected fixture order {expected:?}, got {observed:?}"
            );
            let run_loop: *mut AnyObject = msg_send![class!(NSRunLoop), currentRunLoop];
            let until: *mut AnyObject =
                msg_send![class!(NSDate), dateWithTimeIntervalSinceNow: 0.01f64];
            let _: () = msg_send![run_loop, runUntilDate: until];
        }
    };
    order_at_point([other_number, number]);

    assert_eq!(window::sp_control(ID, SP_TOPMOST, 0, 0, null()), 1);
    assert_eq!(sp_window_keep_below(ID, -1), 2);
    assert_eq!(window::sp_control(ID, SP_TOPMOST, 1, 0, null()), 1);
    assert_eq!(sp_window_keep_below(ID, -1), 1);
    assert_eq!(sp_window_keep_below(ID, 0), 1);
    assert_eq!(level(window), NSFloatingWindowLevel);
    order_at_point([number, other_number]);

    assert_eq!(sp_window_keep_below(ID, 1), 1);
    order_at_point([other_number, number]);
    assert_eq!(sp_window_keep_below(ID, 0), 1);
    assert_eq!(level(window), NSNormalWindowLevel);
    let _: () = msg_send![window, orderFrontRegardless];
    order_at_point([number, other_number]);
    let actual: NSRect = msg_send![window, frame];
    assert_eq!(actual, frame);
    assert_eq!(level(other), NSNormalWindowLevel);

    webview::sp_close(ID);
    assert_eq!(sp_window_keep_below(ID, -1), 0);
    webview::sp_close(PEER);
    println!("PASS: AppKit bottom level, topmost transitions, hidden window and live Window Server stacking");
}
