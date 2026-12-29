//! Exercises real AppKit window lifecycle hooks with a fixture-only Quartz backend.
use super::{associate as backend, sp_window_get_cursor_grab, sp_window_set_cursor_grab, LEASE};
use crate::macos::{entry, input_enabled, webview};
use objc2_app_kit::NSWindow;
use std::{cell::RefCell, ptr};

thread_local! {
    static ASSOCIATIONS: RefCell<Option<Vec<bool>>> = const { RefCell::new(None) };
}

pub(super) fn associate(connected: bool) -> Option<bool> {
    ASSOCIATIONS.with_borrow_mut(|calls| {
        calls.as_mut()?.push(connected);
        Some(true)
    })
}

struct FakeAssociation;

impl FakeAssociation {
    fn install() -> Self {
        ASSOCIATIONS.with_borrow_mut(|calls| assert!(calls.replace(Vec::new()).is_none()));
        Self
    }

    fn assert_calls(&self, expected: &[bool]) {
        ASSOCIATIONS.with_borrow(|calls| assert_eq!(calls.as_deref(), Some(expected)));
    }
}

impl Drop for FakeAssociation {
    fn drop(&mut self) {
        ASSOCIATIONS.with_borrow_mut(|calls| {
            calls.take();
        });
    }
}

fn seed_lease(id: i32) {
    // Eligibility for a real acquisition includes the system pointer position.
    // Start the lease without moving the pointer, then exercise the actual release paths.
    assert!(LEASE.with_borrow_mut(|lease| lease.acquire(id, backend)));
}

unsafe fn create(id: i32) {
    assert_eq!(
        webview::sp_create_window(
            id,
            c"Sharpite cursor lock lifecycle fixture".as_ptr(),
            300,
            180,
            c"about:blank".as_ptr(),
            ptr::null(),
            0,
            0,
            c"".as_ptr(),
            0,
        ),
        1
    );
}

pub(super) unsafe fn run() {
    const ID: i32 = 742;
    const PEER: i32 = 743;
    let association = FakeAssociation::install();
    assert_eq!(sp_window_get_cursor_grab(ID), -1);
    assert_eq!(sp_window_set_cursor_grab(ID, 1), 0);

    create(PEER);
    create(ID);
    let target = entry(ID).expect("fixture window");
    let window = &*target.window.cast::<NSWindow>();
    webview::sp_hide(ID);
    assert!(!window.isVisible());
    assert_eq!(sp_window_set_cursor_grab(ID, 1), 0);
    assert_eq!(sp_window_set_cursor_grab(ID, 2), 0);
    assert_eq!(sp_window_get_cursor_grab(ID), 0);
    association.assert_calls(&[]);
    webview::sp_show(ID);

    seed_lease(ID);
    assert_eq!(sp_window_get_cursor_grab(ID), 1);
    assert_eq!(sp_window_get_cursor_grab(PEER), 0);
    assert_eq!(sp_window_set_cursor_grab(PEER, 0), 0);
    webview::sp_hide(PEER);
    assert_eq!(sp_window_get_cursor_grab(ID), 1);
    association.assert_calls(&[false]);
    webview::sp_hide(ID);
    assert_eq!(sp_window_get_cursor_grab(ID), 0);
    association.assert_calls(&[false, true]);
    webview::sp_show(ID);
    assert!(window.isVisible());
    assert_eq!(sp_window_get_cursor_grab(ID), 0);
    association.assert_calls(&[false, true]);

    seed_lease(ID);
    assert_eq!(input_enabled::sp_window_input_enabled(ID, 0), 1);
    assert!(window.attachedSheet().is_some());
    assert_eq!(sp_window_get_cursor_grab(ID), 0);
    assert_eq!(sp_window_set_cursor_grab(ID, 1), 0);
    association.assert_calls(&[false, true, false, true]);
    assert_eq!(input_enabled::sp_window_input_enabled(ID, 1), 2);
    assert_eq!(sp_window_get_cursor_grab(ID), 0);

    seed_lease(ID);
    webview::sp_close(ID);
    assert_eq!(sp_window_get_cursor_grab(ID), -1);
    assert_eq!(sp_window_get_cursor_grab(PEER), 0);
    webview::sp_close(PEER);
    association.assert_calls(&[false, true, false, true, false, true]);
    println!("PASS: macOS cursor lock release on AppKit hide, input block and close with fixture Quartz backend");
}
