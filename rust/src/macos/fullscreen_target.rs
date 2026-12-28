//! Selected-display AppKit fullscreen. The return value reports submission only.
use super::{entry, is_quitting, window, WindowEntry};
use dispatch2::{DispatchQueue, DispatchTime};
use objc2::{
    msg_send,
    runtime::{AnyObject, Bool},
};
use objc2_foundation::{NSPoint, NSRect};
use std::{
    ptr,
    rc::Rc,
    sync::atomic::{AtomicU64, Ordering},
};

const TITLED: usize = 1;
const RESIZABLE: usize = 1 << 3;
const FULLSCREEN: usize = 1 << 14;
// Request tokens are process-wide so a reused window ID cannot match an old timer.
static NEXT_REQUEST: AtomicU64 = AtomicU64::new(1);
const START_TIMEOUT_NS: i64 = 10_000_000_000;

fn next_request() -> Option<u64> {
    let mut current = NEXT_REQUEST.load(Ordering::Relaxed);
    loop {
        let next = current.checked_add(1)?;
        match NEXT_REQUEST.compare_exchange_weak(
            current,
            next,
            Ordering::Relaxed,
            Ordering::Relaxed,
        ) {
            Ok(_) => return Some(current),
            Err(observed) => current = observed,
        }
    }
}

// Match the integer, top-left AppKit-point rectangles reported by sp_displays.
fn contains(rect: NSRect, top: f64, x: i32, y: i32) -> bool {
    let left = rect.origin.x as i32 as i64;
    let upper = (top - rect.origin.y - rect.size.height) as i32 as i64;
    let width = rect.size.width as i32 as i64;
    let height = rect.size.height as i32 as i64;
    width > 0
        && height > 0
        && (x as i64) >= left
        && (x as i64) < left + width
        && (y as i64) >= upper
        && (y as i64) < upper + height
}

pub(super) unsafe fn restore_origin(w: &WindowEntry) {
    let Some(origin) = w.fullscreen_original_origin.take() else {
        return;
    };
    let _: () = msg_send![w.window, setFrameOrigin: origin];
}

pub(super) unsafe fn request(w: &WindowEntry, enabled: bool) {
    if w.fullscreen_transition.get() {
        w.fullscreen_pending.set(Some(enabled));
        return;
    }
    w.fullscreen_pending.set(None);
    let style: usize = msg_send![w.window, styleMask];
    if (style & FULLSCREEN != 0) != enabled {
        let _: () = msg_send![w.window, toggleFullScreen: ptr::null::<AnyObject>()];
    }
}

pub(super) fn resume_pending(w: &WindowEntry) {
    let Some(enabled) = w.fullscreen_pending.get() else {
        return;
    };
    let style: usize = unsafe { msg_send![w.window, styleMask] };
    if (style & FULLSCREEN != 0) == enabled {
        w.fullscreen_pending.set(None);
        return;
    }
    let id = w.id;
    let window = w.window as usize;
    // Let AppKit return from its transition delegate before reversing direction.
    DispatchQueue::main().exec_async(move || unsafe {
        let Some(w) = entry(id) else { return };
        if !is_quitting() && w.window as usize == window && !w.fullscreen_transition.get() {
            if let Some(enabled) = w.fullscreen_pending.take() {
                request(&w, enabled);
            }
        }
    });
}

// Runs on the main queue. A will-enter delegate callback clears the token, so a
// transition that AppKit has actually started is never cancelled by this timer.
pub(super) unsafe fn expire_request(id: i32, token: u64) {
    if is_quitting() {
        return;
    }
    let Some(w) = entry(id) else { return };
    if w.fullscreen_request.get() != Some(token) {
        return;
    }
    w.fullscreen_request.set(None);
    let style: usize = msg_send![w.window, styleMask];
    w.fullscreen_transition.set(false);
    if style & FULLSCREEN == 0 {
        restore_origin(&w);
    }
    resume_pending(&w);
    super::emit(id, crate::abi::SP_WINDOW_CHANGED, ptr::null(), ptr::null());
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_fullscreen_on_monitor(id: i32, x: i32, y: i32) -> i32 {
    let Some(w) = entry(id) else { return 0 };
    if is_quitting()
        || w.notch
        || w.simple_fullscreen.active()
        || w.simple_fullscreen.changing()
        || w.fullscreen_transition.get()
        || w.fullscreen_original_origin.get().is_some()
    {
        return 0;
    }
    let style: usize = msg_send![w.window, styleMask];
    let visible: Bool = msg_send![w.window, isVisible];
    let minimized: Bool = msg_send![w.window, isMiniaturized];
    if style & (TITLED | RESIZABLE) != TITLED | RESIZABLE
        || style & FULLSCREEN != 0
        || !visible.as_bool()
        || minimized.as_bool()
    {
        return 0;
    }
    let screens = window::screens();
    let Some(top) = window::primary_top(screens) else {
        return 0;
    };
    let count: usize = msg_send![screens, count];
    let mut selected: *mut AnyObject = ptr::null_mut();
    let mut screen_frame = NSRect::default();
    for index in 0..count {
        let screen: *mut AnyObject = msg_send![screens, objectAtIndex: index];
        let frame: NSRect = msg_send![screen, frame];
        if contains(frame, top, x, y) {
            selected = screen;
            screen_frame = frame;
            break;
        }
    }
    if selected.is_null() {
        return 0;
    }
    let current: *mut AnyObject = msg_send![w.window, screen];
    let original: NSRect = msg_send![w.window, frame];
    if !original.origin.x.is_finite()
        || !original.origin.y.is_finite()
        || !original.size.width.is_finite()
        || !original.size.height.is_finite()
        || original.size.width <= 0.0
        || original.size.height <= 0.0
    {
        return 0;
    }
    let Some(token) = next_request() else {
        return 0;
    };
    w.fullscreen_request.set(Some(token));
    w.fullscreen_transition.set(true);
    if DispatchQueue::main()
        .after(DispatchTime::NOW.time(START_TIMEOUT_NS), move || unsafe {
            expire_request(id, token);
        })
        .is_err()
    {
        w.fullscreen_request.set(None);
        w.fullscreen_transition.set(false);
        return 0;
    }
    if current != selected {
        w.fullscreen_original_origin.set(Some(original.origin));
        let origin = NSPoint::new(
            screen_frame.origin.x + (screen_frame.size.width - original.size.width) / 2.0,
            screen_frame.origin.y + (screen_frame.size.height - original.size.height) / 2.0,
        );
        let _: () = msg_send![w.window, setFrameOrigin: origin];
        if !entry(id).is_some_and(|live| Rc::ptr_eq(&live, &w)) {
            return 0;
        }
        let actual: *mut AnyObject = msg_send![w.window, screen];
        if actual != selected {
            w.fullscreen_request.set(None);
            w.fullscreen_transition.set(false);
            restore_origin(&w);
            return 0;
        }
    }
    w.fullscreen_pending.set(None);
    let _: () = msg_send![w.window, toggleFullScreen: ptr::null::<AnyObject>()];
    1
}

#[cfg(test)]
mod tests {
    use super::*;
    use objc2_foundation::NSSize;

    #[test]
    fn display_bounds_use_top_left_points_and_exclusive_edges() {
        let frame = NSRect::new(NSPoint::new(-1200.0, -200.0), NSSize::new(1200.0, 900.0));
        assert!(contains(frame, 800.0, -1200, 100));
        assert!(contains(frame, 800.0, -1, 999));
        assert!(!contains(frame, 800.0, 0, 100));
        assert!(!contains(frame, 800.0, -1200, 1000));
    }
}
