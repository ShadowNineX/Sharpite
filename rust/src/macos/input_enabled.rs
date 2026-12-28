//! Window-modal input blocking using a sheet owned by the affected window.
use super::{entry, is_quitting, WindowEntry};
use objc2::{rc::Retained, MainThreadMarker};
use objc2_app_kit::NSWindowStyleMask;
use objc2_app_kit::{NSApplication, NSBackingStoreType, NSColor, NSTextField, NSWindow};
use objc2_foundation::{NSPoint, NSRect, NSSize, NSString};
use std::{
    cell::{Cell, RefCell},
    ptr,
};

#[derive(Default)]
pub(super) struct InputBlocker {
    sheet: RefCell<Option<Retained<NSWindow>>>,
    changing: Cell<bool>,
}

unsafe fn window(w: &WindowEntry) -> &NSWindow {
    &*w.window.cast::<NSWindow>()
}

fn attached_to(sheet: &NSWindow, parent: &NSWindow) -> bool {
    sheet
        .sheetParent()
        .is_some_and(|owner| ptr::eq(&*owner, parent))
}

fn end_owned(parent: &NSWindow, sheet: &NSWindow) {
    if attached_to(sheet, parent) {
        parent.endSheet(sheet);
        if attached_to(sheet, parent)
            && parent
                .attachedSheet()
                .is_some_and(|attached| ptr::eq(&*attached, sheet))
        {
            // End the logical attachment before exposing the new input state.
            sheet.orderOut(None);
        }
    }
}

fn read(parent: &NSWindow) -> i32 {
    if parent.attachedSheet().is_some() {
        1
    } else {
        2
    }
}

fn make_sheet(mtm: MainThreadMarker) -> Retained<NSWindow> {
    let label = NSTextField::labelWithString(&NSString::from_str("Input is disabled"), mtm);
    label.setTextColor(Some(&NSColor::secondaryLabelColor()));
    label.sizeToFit();
    let label_size = label.frame().size;
    let size = NSSize::new(label_size.width + 48.0, label_size.height + 30.0);
    let sheet = unsafe {
        NSWindow::initWithContentRect_styleMask_backing_defer(
            mtm.alloc(),
            NSRect::new(NSPoint::new(0.0, 0.0), size),
            NSWindowStyleMask::Titled,
            NSBackingStoreType::Buffered,
            false,
        )
    };
    unsafe { sheet.setReleasedWhenClosed(false) };
    sheet.setExcludedFromWindowsMenu(true);
    label.setFrameOrigin(NSPoint::new(24.0, 15.0));
    if let Some(content) = sheet.contentView() {
        content.addSubview(&label);
    }
    sheet
}

fn restore_key(app: &NSApplication, previous: Option<Retained<NSWindow>>, changed: &NSWindow) {
    if let Some(previous) = previous.filter(|previous| !ptr::eq(&**previous, changed)) {
        if app
            .keyWindow()
            .is_some_and(|current| ptr::eq(&*current, changed))
            && previous.isVisible()
            && previous.canBecomeKeyWindow()
        {
            previous.makeKeyWindow();
        }
    }
}

pub(super) unsafe fn detach(w: &WindowEntry) {
    // Drop the borrow before AppKit can run delegate callbacks.
    let sheet = w.input_blocker.sheet.borrow_mut().take();
    if let Some(sheet) = sheet {
        end_owned(window(w), &sheet);
    }
}

fn live(w: &WindowEntry) -> bool {
    !unsafe { is_quitting() } && entry(w.id).is_some_and(|current| current.window == w.window)
}

unsafe fn update(w: &WindowEntry, enabled: bool, mtm: MainThreadMarker) -> i32 {
    let parent = window(w);
    let app = NSApplication::sharedApplication(mtm);
    let old = w.input_blocker.sheet.borrow().clone();
    if enabled {
        if let Some(sheet) = old {
            if attached_to(&sheet, parent) {
                let previous = app
                    .keyWindow()
                    .filter(|previous| !ptr::eq(&**previous, &*sheet));
                end_owned(parent, &sheet);
                if live(w) {
                    restore_key(&app, previous, parent);
                }
            }
            if !attached_to(&sheet, parent) {
                w.input_blocker.sheet.borrow_mut().take();
            }
        }
    } else {
        if old.as_ref().is_some_and(|sheet| attached_to(sheet, parent)) {
            return read(parent);
        }
        if parent.attachedSheet().is_some() {
            return 0;
        }
        if !parent.isVisible()
            || parent.isMiniaturized()
            || !w.focusable.get()
            || w.fullscreen_transition.get()
            || app.modalWindow().is_some()
        {
            return 0;
        }
        let previous = app
            .keyWindow()
            .filter(|previous| !ptr::eq(&**previous, parent));
        let sheet = make_sheet(mtm);
        if !live(w) || parent.attachedSheet().is_some() {
            return 0;
        }
        super::cursor_grab::release_window(w.id);
        w.input_blocker.sheet.replace(Some(sheet.clone()));
        parent.beginSheet_completionHandler(&sheet, None);
        if !live(w) {
            end_owned(parent, &sheet);
            return 0;
        }
        if !attached_to(&sheet, parent) {
            w.input_blocker.sheet.borrow_mut().take();
            return 0;
        }
        restore_key(&app, previous, &sheet);
    }
    if live(w) {
        read(parent)
    } else {
        0
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_input_enabled(id: i32, value: i32) -> i32 {
    let Some(mtm) = MainThreadMarker::new() else {
        return 0;
    };
    if !(-1..=1).contains(&value) || is_quitting() {
        return 0;
    }
    let Some(w) = entry(id).filter(|w| !w.notch) else {
        return 0;
    };
    if value == -1 {
        return read(window(&w));
    }
    if w.input_blocker.changing.replace(true) {
        return 0;
    }
    let result = update(&w, value == 1, mtm);
    w.input_blocker.changing.set(false);
    result
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::{webview, window as native_window};
    use crate::abi::{SP_FOCUSABLE, SP_OWNER};
    use objc2::{class, msg_send, runtime::AnyObject};
    use std::time::{Duration, Instant};

    const ID: i32 = 735;
    const PEER: i32 = 736;
    let mtm = MainThreadMarker::new().expect("main AppKit thread");
    let create = |id| {
        assert_eq!(
            webview::sp_create_window(
                id,
                c"Input fixture".as_ptr(),
                300,
                180,
                c"about:blank".as_ptr(),
                ptr::null(),
                0,
                0,
                c"".as_ptr(),
                0
            ),
            1
        );
    };
    let wait = |ready: &dyn Fn() -> bool| {
        let deadline = Instant::now() + Duration::from_secs(3);
        while !ready() {
            assert!(Instant::now() < deadline, "AppKit did not settle the sheet");
            let run_loop: *mut AnyObject = msg_send![class!(NSRunLoop), currentRunLoop];
            let until: *mut AnyObject =
                msg_send![class!(NSDate), dateWithTimeIntervalSinceNow: 0.01f64];
            let _: () = msg_send![run_loop, runUntilDate: until];
        }
    };
    assert_eq!(sp_window_input_enabled(ID, -1), 0);
    create(ID);
    create(PEER);
    let w = entry(ID).expect("owned fixture window");
    let parent = window(&w);
    assert_eq!(sp_window_input_enabled(ID, 2), 0);
    assert_eq!(sp_window_input_enabled(ID, -1), 2);
    assert_eq!(native_window::sp_extra(ID, SP_FOCUSABLE, 0, ptr::null()), 1);
    assert_eq!(sp_window_input_enabled(ID, 0), 0);
    assert!(!parent.canBecomeKeyWindow());
    assert_eq!(native_window::sp_extra(ID, SP_FOCUSABLE, 1, ptr::null()), 1);
    webview::sp_hide(ID);
    assert_eq!(sp_window_input_enabled(ID, 0), 0);
    assert!(!parent.isVisible());
    webview::sp_show(ID);

    let foreign = make_sheet(mtm);
    parent.beginSheet_completionHandler(&foreign, None);
    assert!(attached_to(&foreign, parent));
    assert_eq!(sp_window_input_enabled(ID, -1), 1);
    assert_eq!(sp_window_input_enabled(ID, 0), 0);
    assert_eq!(sp_window_input_enabled(ID, 1), 1);
    assert!(w.input_blocker.sheet.borrow().is_none());
    assert!(attached_to(&foreign, parent));
    parent.endSheet(&foreign);
    wait(&|| sp_window_input_enabled(ID, -1) == 2);

    assert_eq!(native_window::sp_extra(ID, SP_OWNER, PEER, ptr::null()), 1);
    assert_eq!(sp_window_input_enabled(ID, 0), 1);
    let owned = parent.attachedSheet().expect("owned blocker");
    assert!(attached_to(&owned, parent));
    assert_eq!(sp_window_input_enabled(ID, 0), 1);
    assert_eq!(parent.sheets().count(), 1);
    assert_eq!(sp_window_input_enabled(PEER, -1), 2);
    assert_eq!(sp_window_input_enabled(ID, 1), 2);
    assert_eq!(sp_window_input_enabled(ID, 1), 2);
    assert!(w.input_blocker.sheet.borrow().is_none());
    let owner = entry(PEER).expect("owner fixture window");
    assert!(parent
        .parentWindow()
        .is_some_and(|parent| ptr::eq(&*parent, window(&owner))));

    assert_eq!(sp_window_input_enabled(ID, 0), 1);
    let blocker = parent.attachedSheet().expect("second owned blocker");
    webview::sp_close(ID);
    assert_eq!(sp_window_input_enabled(ID, -1), 0);
    wait(&|| blocker.sheetParent().is_none());
    assert_eq!(sp_window_input_enabled(PEER, -1), 2);
    webview::sp_close(PEER);
    println!("PASS: AppKit input blocker readback, unrelated sheet retention, peer isolation and programmatic close");
}
