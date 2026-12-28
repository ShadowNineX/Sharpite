//! AppKit cursor rectangles bound to a Sharpite WKWebView.
use super::{entry, is_quitting, owner, WindowEntry};
use block2::RcBlock;
use objc2::{
    class, msg_send,
    rc::Retained,
    runtime::{AnyObject, Bool, Sel},
    AllocAnyThread, MainThreadMarker,
};
use objc2_app_kit::{
    NSApplication, NSCompositingOperation, NSCursor, NSCursorFrameResizeDirections,
    NSCursorFrameResizePosition, NSEvent, NSImage, NSRectFillUsingOperation, NSView, NSWindow,
};
use objc2_foundation::{NSPoint, NSRect, NSSize};
use std::{
    cell::RefCell,
    ffi::{c_char, CStr},
};

#[derive(Default)]
pub(super) struct State {
    icon: RefCell<Option<Retained<NSCursor>>>,
    hidden: RefCell<Option<Retained<NSCursor>>>,
}

fn preferred<T: Clone>(hidden: Option<&T>, icon: Option<&T>) -> Option<T> {
    hidden.or(icon).cloned()
}

impl State {
    fn preferred(&self) -> Option<Retained<NSCursor>> {
        preferred(self.hidden.borrow().as_ref(), self.icon.borrow().as_ref())
    }

    fn set_visible(&self, visible: bool) {
        if visible {
            self.hidden.borrow_mut().take();
        } else if self.hidden.borrow().is_none() {
            let draw = RcBlock::new(|rect: NSRect| {
                NSRectFillUsingOperation(rect, NSCompositingOperation::Clear);
                Bool::YES
            });
            let image =
                NSImage::imageWithSize_flipped_drawingHandler(NSSize::new(16., 16.), false, &draw);
            let cursor =
                NSCursor::initWithImage_hotSpot(NSCursor::alloc(), &image, NSPoint::new(0., 0.));
            self.hidden.replace(Some(cursor));
        }
    }
}

#[allow(deprecated)] // These documented resize cursors also work on macOS 11–14.
fn standard_cursor(name: &[u8]) -> Option<Retained<NSCursor>> {
    use NSCursorFrameResizePosition as Frame;
    Some(match name {
        b"default" => NSCursor::arrowCursor(),
        b"pointer" => NSCursor::pointingHandCursor(),
        b"crosshair" => NSCursor::crosshairCursor(),
        b"text" => NSCursor::IBeamCursor(),
        b"vertical-text" => NSCursor::IBeamCursorForVerticalLayout(),
        b"grab" => NSCursor::openHandCursor(),
        b"grabbing" => NSCursor::closedHandCursor(),
        b"copy" => NSCursor::dragCopyCursor(),
        b"alias" => NSCursor::dragLinkCursor(),
        b"no-drop" | b"not-allowed" => NSCursor::operationNotAllowedCursor(),
        b"context-menu" => NSCursor::contextualMenuCursor(),
        b"e-resize" => NSCursor::resizeRightCursor(),
        b"n-resize" => NSCursor::resizeUpCursor(),
        b"s-resize" => NSCursor::resizeDownCursor(),
        b"w-resize" => NSCursor::resizeLeftCursor(),
        b"ew-resize" | b"col-resize" => NSCursor::resizeLeftRightCursor(),
        b"ns-resize" | b"row-resize" => NSCursor::resizeUpDownCursor(),
        b"zoom-in" if objc2::available!(macos = 15.0) => NSCursor::zoomInCursor(),
        b"zoom-out" if objc2::available!(macos = 15.0) => NSCursor::zoomOutCursor(),
        b"ne-resize" => {
            return frame_cursor(Frame::TopRight, NSCursorFrameResizeDirections::Outward)
        }
        b"nw-resize" => {
            return frame_cursor(Frame::TopLeft, NSCursorFrameResizeDirections::Outward)
        }
        b"se-resize" => {
            return frame_cursor(Frame::BottomRight, NSCursorFrameResizeDirections::Outward)
        }
        b"sw-resize" => {
            return frame_cursor(Frame::BottomLeft, NSCursorFrameResizeDirections::Outward)
        }
        b"nesw-resize" => return frame_cursor(Frame::TopRight, NSCursorFrameResizeDirections::All),
        b"nwse-resize" => return frame_cursor(Frame::TopLeft, NSCursorFrameResizeDirections::All),
        _ => return None,
    })
}

fn frame_cursor(
    position: NSCursorFrameResizePosition,
    directions: NSCursorFrameResizeDirections,
) -> Option<Retained<NSCursor>> {
    if !objc2::available!(macos = 15.0) {
        return None;
    }
    Some(NSCursor::frameResizeCursorFromPosition_inDirections(
        position, directions,
    ))
}

unsafe fn eligible(w: &WindowEntry, mtm: MainThreadMarker) -> bool {
    if w.notch || !w.focusable.get() || w.fullscreen_transition.get() || is_quitting() {
        return false;
    }
    let app = NSApplication::sharedApplication(mtm);
    let window = &*w.window.cast::<NSWindow>();
    app.isActive()
        && app.modalWindow().is_none()
        && window.isKeyWindow()
        && window.isVisible()
        && window.isOnActiveSpace()
        && !window.isMiniaturized()
        && !window.ignoresMouseEvents()
        && window.attachedSheet().is_none()
}

unsafe fn set_if_under_pointer(w: &WindowEntry, mtm: MainThreadMarker, cursor: &NSCursor) -> bool {
    if !eligible(w, mtm) {
        return false;
    }
    let window = &*w.window.cast::<NSWindow>();
    let view = &*w.view.cast::<NSView>();
    let point = NSEvent::mouseLocation();
    let local = view.convertPoint_fromView(window.convertPointFromScreen(point), None);
    let number = window.windowNumber();
    if number <= 0
        || !super::cursor::contains(view.visibleRect(), local)
        || NSWindow::windowNumberAtPoint_belowWindowWithWindowNumber(point, 0, mtm) != number
    {
        return false;
    }
    cursor.set();
    true
}

pub(super) unsafe extern "C-unwind" fn reset_cursor_rects(this: *mut AnyObject, _: Sel) {
    if let Some(mtm) = MainThreadMarker::new() {
        if let Some(w) = owner(this).filter(|w| w.view == this && eligible(w, mtm)) {
            if let Some(cursor) = w.cursor_appearance.preferred() {
                let view = &*this.cast::<NSView>();
                let rect = view.visibleRect();
                if rect.size.width > 0. && rect.size.height > 0. {
                    view.addCursorRect_cursor(rect, &cursor);
                    return;
                }
            }
        }
    }
    let _: () = msg_send![super(this, class!(WKWebView)), resetCursorRects];
}

pub(super) unsafe extern "C-unwind" fn cursor_update(
    this: *mut AnyObject,
    _: Sel,
    event: *mut AnyObject,
) {
    if let Some(mtm) = MainThreadMarker::new() {
        if let Some(w) = owner(this).filter(|w| w.view == this) {
            if let Some(cursor) = w.cursor_appearance.preferred() {
                if set_if_under_pointer(&w, mtm, &cursor) {
                    return;
                }
            }
        }
    }
    let _: () = msg_send![super(this, class!(WKWebView)), cursorUpdate: event];
}

unsafe fn invalidate(w: &WindowEntry, mtm: MainThreadMarker) {
    let window = &*w.window.cast::<NSWindow>();
    let view = &*w.view.cast::<NSView>();
    window.invalidateCursorRectsForView(view);
    if let Some(cursor) = w.cursor_appearance.preferred() {
        set_if_under_pointer(w, mtm, &cursor);
    }
}

pub(super) unsafe fn focus_changed(w: &WindowEntry) {
    if w.cursor_appearance.preferred().is_some() {
        if let Some(mtm) = MainThreadMarker::new() {
            invalidate(w, mtm);
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_set_cursor_icon(id: i32, name: *const c_char) -> i32 {
    let Some(mtm) = MainThreadMarker::new() else {
        return 0;
    };
    let Some(w) = entry(id).filter(|w| !w.notch && !is_quitting()) else {
        return 0;
    };
    let icon = if name.is_null() || CStr::from_ptr(name).to_bytes() == b"auto" {
        None
    } else {
        let Some(cursor) = standard_cursor(CStr::from_ptr(name).to_bytes()) else {
            return 0;
        };
        Some(cursor)
    };
    w.cursor_appearance.icon.replace(icon);
    invalidate(&w, mtm);
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_set_cursor_visible(id: i32, visible: i32) -> i32 {
    let Some(mtm) = MainThreadMarker::new() else {
        return 0;
    };
    let Some(w) = entry(id).filter(|w| !w.notch && !is_quitting()) else {
        return 0;
    };
    if !matches!(visible, 0 | 1) {
        return 0;
    }
    w.cursor_appearance.set_visible(visible != 0);
    invalidate(&w, mtm);
    1
}

#[cfg(test)]
#[path = "cursor_appearance_tests.rs"]
mod tests;

#[cfg(feature = "native-probes")]
#[path = "cursor_appearance_probe.rs"]
mod native_probe;

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    native_probe::run();
}
