//! Foreground fixed-position cursor lock with one AppKit window owner.
use super::{entry, is_quitting};
use objc2::MainThreadMarker;
use objc2_app_kit::{NSApplication, NSEvent, NSWindow};
use objc2_core_graphics::{CGAssociateMouseAndMouseCursorPosition, CGError};
use std::cell::RefCell;

#[derive(Default)]
struct Lease {
    owner: Option<i32>,
    restoring: bool,
}

impl Lease {
    fn held(&self, id: i32) -> bool {
        self.owner == Some(id) && !self.restoring
    }

    fn acquire(&mut self, id: i32, associate: impl FnOnce(bool) -> bool) -> bool {
        if self.owner.is_some() {
            return self.held(id);
        }
        if !associate(false) {
            return false;
        }
        self.owner = Some(id);
        true
    }

    fn release(&mut self, id: Option<i32>, associate: impl FnOnce(bool) -> bool) -> bool {
        let Some(owner) = self.owner else { return true };
        if id.is_some_and(|id| id != owner) {
            return false;
        }
        if associate(true) {
            *self = Self::default();
            return true;
        }
        // Keep retrying restoration on activation or a subsequent explicit
        // request. A failing release must never allow another acquisition.
        self.restoring = true;
        false
    }
}

thread_local! {
    static LEASE: RefCell<Lease> = RefCell::new(Lease::default());
}

fn associate(connected: bool) -> bool {
    #[cfg(feature = "native-probes")]
    if let Some(result) = native_probe::associate(connected) {
        return result;
    }
    CGAssociateMouseAndMouseCursorPosition(connected) == CGError::Success
}

pub(super) fn release_window(id: i32) {
    LEASE.with_borrow_mut(|lease| lease.release(Some(id), associate));
}

pub(super) fn release_app() {
    LEASE.with_borrow_mut(|lease| lease.release(None, associate));
}

pub(super) fn retry_restore() {
    LEASE.with_borrow_mut(|lease| {
        if lease.restoring {
            lease.release(None, associate);
        }
    });
}

pub(super) fn release_escape() -> bool {
    LEASE.with_borrow_mut(|lease| lease.owner.is_some() && lease.release(None, associate))
}

pub(super) fn owns_lock() -> bool {
    LEASE.with_borrow(|lease| lease.owner.is_some())
}

pub(super) fn release_outside_content(id: i32) {
    if !LEASE.with_borrow(|lease| lease.held(id)) {
        return;
    }
    let contained = MainThreadMarker::new().is_some_and(|mtm| {
        entry(id).is_some_and(|w| {
            let window = unsafe { &*w.window.cast::<NSWindow>() };
            window_has_pointer(window, mtm)
        })
    });
    if !contained {
        release_window(id);
    }
}

fn window_has_pointer(window: &NSWindow, mtm: MainThreadMarker) -> bool {
    let number = window.windowNumber();
    let pointer = NSEvent::mouseLocation();
    number > 0
        && window.contentView().is_some_and(|view| {
            let local = view.convertPoint_fromView(window.convertPointFromScreen(pointer), None);
            super::cursor::contains(view.bounds(), local)
        })
        && NSWindow::windowNumberAtPoint_belowWindowWithWindowNumber(pointer, 0, mtm) == number
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_get_cursor_grab(id: i32) -> i32 {
    if MainThreadMarker::new().is_none()
        || is_quitting()
        || entry(id).is_none_or(|window| window.notch)
    {
        return -1;
    }
    i32::from(LEASE.with_borrow(|lease| lease.held(id)))
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_set_cursor_grab(id: i32, enabled: i32) -> i32 {
    let Some(mtm) = MainThreadMarker::new() else {
        return 0;
    };
    if is_quitting() || !matches!(enabled, 0 | 1) {
        return 0;
    }
    let Some(w) = entry(id).filter(|window| !window.notch) else {
        return 0;
    };
    if enabled == 0 {
        return i32::from(LEASE.with_borrow_mut(|lease| lease.release(Some(id), associate)));
    }

    let app = NSApplication::sharedApplication(mtm);
    let window = &*w.window.cast::<NSWindow>();
    if !super::app::can_release_cursor_with_escape()
        || !app.isActive()
        || app.modalWindow().is_some()
        || !w.focusable.get()
        || w.fullscreen_transition.get()
        || !window.isKeyWindow()
        || !window.isVisible()
        || !window.isOnActiveSpace()
        || window.isMiniaturized()
        || window.ignoresMouseEvents()
        || window.attachedSheet().is_some()
        || !window_has_pointer(window, mtm)
    {
        release_window(id);
        return 0;
    }

    retry_restore();
    i32::from(LEASE.with_borrow_mut(|lease| lease.acquire(id, associate)))
}

#[cfg(feature = "native-probes")]
#[path = "cursor_grab_probe.rs"]
mod native_probe;

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    native_probe::run();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_the_owner_can_release_a_successful_lease() {
        let mut lease = Lease::default();
        let mut calls = Vec::new();
        assert!(lease.acquire(1, |value| {
            calls.push(value);
            true
        }));
        assert!(lease.held(1));
        assert!(!lease.held(2));
        assert!(lease.acquire(1, |_| panic!("already held")));
        assert!(!lease.acquire(2, |_| panic!("another window owns the lock")));
        assert!(!lease.release(Some(2), |_| panic!("peer must not unlock")));
        assert!(lease.release(Some(1), |value| {
            calls.push(value);
            true
        }));
        assert!(lease.release(None, |_| panic!("already released")));
        assert_eq!(calls, [false, true]);
    }

    #[test]
    fn failed_restore_blocks_acquisition_until_the_backend_recovers() {
        let mut lease = Lease::default();
        assert!(!lease.acquire(1, |_| false));
        assert!(!lease.held(1));
        assert!(lease.acquire(1, |_| true));
        assert!(!lease.release(None, |connected| {
            assert!(connected);
            false
        }));
        assert!(!lease.held(1));
        assert!(!lease.acquire(1, |_| panic!("restore is pending")));
        assert!(!lease.acquire(2, |_| panic!("restore is pending")));
        assert!(lease.release(None, |connected| connected));
        assert!(!lease.held(1));
        assert!(lease.acquire(2, |connected| !connected));
    }
}
