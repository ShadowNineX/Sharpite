use super::{entry, is_initialized, is_quitting, window};
use objc2::MainThreadMarker;
use objc2_app_kit::{NSApplication, NSEvent, NSWindow};
use objc2_core_graphics::{CGError, CGEvent, CGWarpMouseCursorPosition};
use objc2_foundation::{NSPoint, NSRect};

pub(super) fn contains(rect: NSRect, point: NSPoint) -> bool {
    point.x >= rect.origin.x
        && point.y >= rect.origin.y
        && point.x < rect.origin.x + rect.size.width
        && point.y < rect.origin.y + rect.size.height
}

fn to_desktop(point: NSPoint, primary_top: f64) -> NSPoint {
    NSPoint::new(point.x, primary_top - point.y)
}

// Quartz can quantize a fractional destination to the display's cursor grid.
// One screen point covers that rounding on both standard and Retina displays.
fn within_screen_point(a: NSPoint, b: NSPoint) -> bool {
    (a.x - b.x).abs() <= 1. && (a.y - b.y).abs() <= 1.
}

fn from_top_left(bounds: NSRect, flipped: bool, scale: f64, x: f64, y: f64) -> NSPoint {
    let vertical = if flipped {
        y
    } else {
        // The top edge of an unflipped view is exclusive. Keep requests
        // for its first row half a backing pixel inside the content.
        let half_pixel = (0.5 / scale.max(1.)).min(bounds.size.height / 2.);
        (bounds.size.height - y).min(bounds.size.height - half_pixel)
    };
    NSPoint::new(bounds.origin.x + x, bounds.origin.y + vertical)
}

#[no_mangle]
pub unsafe extern "C" fn sp_cursor_position(x: *mut f64, y: *mut f64) -> i32 {
    if x.is_null()
        || y.is_null()
        || MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
    {
        return 0;
    }
    let Some(top) = window::primary_top(window::screens()) else {
        return 0;
    };
    let position = to_desktop(NSEvent::mouseLocation(), top);
    if !position.x.is_finite() || !position.y.is_finite() {
        return 0;
    }
    *x = position.x;
    *y = position.y;
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_move_cursor(id: i32, x: f64, y: f64) -> i32 {
    let Some(mtm) = MainThreadMarker::new() else {
        return 0;
    };
    if is_quitting() || !x.is_finite() || !y.is_finite() || x < 0. || y < 0. {
        return 0;
    }
    let Some(w) =
        entry(id).filter(|w| !w.notch && w.focusable.get() && !w.fullscreen_transition.get())
    else {
        return 0;
    };
    let app = NSApplication::sharedApplication(mtm);
    let window = &*w.window.cast::<NSWindow>();
    if !app.isActive()
        || app.modalWindow().is_some()
        || !window.isKeyWindow()
        || !window.isVisible()
        || !window.isOnActiveSpace()
        || window.isMiniaturized()
        || window.ignoresMouseEvents()
        || window.attachedSheet().is_some()
    {
        return 0;
    }
    let Some(view) = window.contentView() else {
        return 0;
    };
    let bounds = view.bounds();
    if x >= bounds.size.width || y >= bounds.size.height {
        return 0;
    }

    let current = NSEvent::mouseLocation();
    let current_in_window = window.convertPointFromScreen(current);
    let current_in_view = view.convertPoint_fromView(current_in_window, None);
    let number = window.windowNumber();
    if number <= 0
        || !contains(bounds, current_in_view)
        || NSWindow::windowNumberAtPoint_belowWindowWithWindowNumber(current, 0, mtm) != number
    {
        return 0;
    }

    let point = from_top_left(bounds, view.isFlipped(), window.backingScaleFactor(), x, y);
    if !contains(bounds, point) {
        return 0;
    }
    let target = window.convertPointToScreen(view.convertPoint_toView(point, None));
    if NSWindow::windowNumberAtPoint_belowWindowWithWindowNumber(target, 0, mtm) != number {
        return 0;
    }
    let Some(top) = window::primary_top(window::screens()) else {
        return 0;
    };
    let position = to_desktop(target, top);
    if CGWarpMouseCursorPosition(position) != CGError::Success {
        return 0;
    }
    // Sample the Window Server's current location without posting a mouse
    // event or waiting for the application's next input event.
    i32::from(
        CGEvent::new(None).is_some_and(|snapshot| {
            within_screen_point(CGEvent::location(Some(&snapshot)), position)
        }),
    )
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::webview;
    use crate::abi::SP_FOCUS;
    use objc2::{class, msg_send, runtime::AnyObject};
    use std::{
        cell::Cell,
        ptr::null,
        time::{Duration, Instant},
    };

    assert_eq!(std::env::var("GITHUB_ACTIONS").as_deref(), Ok("true"));
    assert_eq!(
        std::env::var("RUNNER_ENVIRONMENT").as_deref(),
        Ok("github-hosted")
    );

    struct RestoreCursor<'a>(NSPoint, &'a Cell<bool>);
    impl Drop for RestoreCursor<'_> {
        fn drop(&mut self) {
            self.1
                .set(CGWarpMouseCursorPosition(self.0) == CGError::Success);
        }
    }

    let wait = |ready: &dyn Fn() -> bool| {
        let deadline = Instant::now() + Duration::from_secs(3);
        loop {
            if ready() {
                return true;
            }
            if Instant::now() >= deadline {
                return false;
            }
            let run_loop: *mut AnyObject = msg_send![class!(NSRunLoop), currentRunLoop];
            let until: *mut AnyObject =
                msg_send![class!(NSDate), dateWithTimeIntervalSinceNow: 0.01f64];
            let _: () = msg_send![run_loop, runUntilDate: until];
        }
    };

    const ID: i32 = 742;
    assert_eq!(
        webview::sp_create_window(
            ID,
            c"AppKit cursor fixture".as_ptr(),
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
    let w = entry(ID).expect("AppKit cursor fixture window");
    let shell = &*w.window.cast::<NSWindow>();
    let view = shell.contentView().expect("AppKit cursor fixture content");
    let mtm = MainThreadMarker::new().expect("AppKit main thread");
    let app = NSApplication::sharedApplication(mtm);
    assert_eq!(window::sp_control(ID, SP_FOCUS, 0, 0, null()), 1);
    if !wait(&|| app.isActive() && shell.isKeyWindow()) {
        webview::sp_close(ID);
        println!("SKIP: AppKit runner did not activate the cursor fixture");
        return;
    }
    let bounds = view.bounds();
    let scale = shell.backingScaleFactor();
    let to_screen = |x, y| {
        shell.convertPointToScreen(
            view.convertPoint_toView(from_top_left(bounds, view.isFlipped(), scale, x, y), None),
        )
    };
    let original = NSEvent::mouseLocation();
    let top = window::primary_top(window::screens()).expect("AppKit primary screen");
    let initial = to_screen(29., 39.);
    let target = to_screen(81., 62.);
    let number = shell.windowNumber();
    let belongs_here =
        |point| NSWindow::windowNumberAtPoint_belowWindowWithWindowNumber(point, 0, mtm) == number;
    assert_eq!(sp_window_move_cursor(0, 81., 62.), 0);
    assert_eq!(sp_window_move_cursor(ID, -1., 62.), 0);
    assert_eq!(sp_window_move_cursor(ID, bounds.size.width, 62.), 0);
    assert_eq!(sp_window_move_cursor(ID, f64::NAN, 62.), 0);
    if !belongs_here(initial) || !belongs_here(target) {
        webview::sp_close(ID);
        println!("SKIP: AppKit runner obscured the cursor fixture content");
        return;
    }
    if !belongs_here(original) {
        assert_eq!(sp_window_move_cursor(ID, 81., 62.), 0);
    }

    let restored = Cell::new(false);
    let restore = RestoreCursor(to_desktop(original, top), &restored);
    // The release probe uses panic=abort. Record the outcome and end the
    // restore scope before assertions so a test failure still restores it.
    let result = if CGWarpMouseCursorPosition(to_desktop(initial, top)) != CGError::Success
        || !wait(&|| within_screen_point(NSEvent::mouseLocation(), initial))
    {
        None
    } else {
        let accepted = sp_window_move_cursor(ID, 81., 62.) == 1;
        let moved = accepted && wait(&|| within_screen_point(NSEvent::mouseLocation(), target));
        let (mut x, mut y) = (f64::NAN, f64::NAN);
        let reported = sp_cursor_position(&mut x, &mut y) == 1;
        Some(moved && reported && within_screen_point(NSPoint::new(x, y), to_desktop(target, top)))
    };
    drop(restore);
    assert!(
        wait(&|| NSEvent::mouseLocation() == original),
        "the original pointer position was not restored (Quartz accepted the restore: {})",
        restored.get(),
    );
    webview::sp_hide(ID);
    assert_eq!(sp_window_move_cursor(ID, 81., 62.), 0);
    webview::sp_close(ID);
    match result {
        Some(passed) => {
            assert!(
                passed,
                "owned AppKit cursor movement or desktop location readback failed"
            );
            println!("PASS: AppKit cursor desktop read, owned-window move, scope checks and exact restore");
        }
        None => println!("SKIP: AppKit runner refused cursor movement within the fixture"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use objc2_foundation::NSSize;

    #[test]
    fn cursor_coordinates_match_desktop_points_and_flipped_content() {
        let bounds = NSRect::new(NSPoint::new(4., 7.), NSSize::new(100., 80.));
        let flipped = from_top_left(bounds, true, 2., 15., 20.);
        assert_eq!(flipped, NSPoint::new(19., 27.));
        let unflipped = from_top_left(bounds, false, 2., 15., 20.);
        assert_eq!(unflipped, NSPoint::new(19., 67.));
        assert!(contains(bounds, from_top_left(bounds, false, 2., 0., 0.)));
        assert!(contains(bounds, from_top_left(bounds, false, 2., 0., 79.9)));
        assert_eq!(
            to_desktop(NSPoint::new(-15., 812.), 800.),
            NSPoint::new(-15., -12.)
        );
        let target = NSPoint::new(-15.5, 12.5);
        assert!(within_screen_point(NSPoint::new(-15., 13.), target));
        assert!(!within_screen_point(NSPoint::new(-17., 13.), target));
        assert!(!within_screen_point(NSPoint::new(f64::NAN, 13.), target));
    }
}
