//! Synchronous native dialogs, tracked per owner while their modal loop runs.
use crate::abi::*;
use crate::file_dialog_filters::{parse_named_filters, NamedFilter};
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
};
use objc2_app_kit::{NSAlertFirstButtonReturn, NSAlertStyle};
use objc2_foundation::NSString;
use std::{
    cell::RefCell,
    collections::HashMap,
    ffi::{c_char, c_void, CStr},
    ptr,
};
#[link(name = "UniformTypeIdentifiers", kind = "framework")]
extern "C" {}

#[path = "dialog_filters.rs"]
mod dialog_filters;
#[path = "message_buttons.rs"]
mod message_buttons;
#[cfg(feature = "native-probes")]
pub(in crate::macos) use message_buttons::probe as message_buttons_probe;
thread_local! { static DIALOGS: RefCell<HashMap<i32,*mut AnyObject>> = RefCell::new(HashMap::new()); }
unsafe fn text(value: *const c_char) -> objc2::rc::Retained<NSString> {
    if value.is_null() {
        NSString::from_str("")
    } else {
        NSString::from_str(&CStr::from_ptr(value).to_string_lossy())
    }
}
unsafe fn available(id: i32) -> bool {
    !super::super::get_window(id).is_null()
        && !super::super::is_quitting()
        && DIALOGS.with(|d| !d.borrow().contains_key(&id))
        && !message_buttons::is_open(id)
}
unsafe fn run(id: i32, dialog: *mut AnyObject, runner: *mut AnyObject) -> isize {
    let _: *mut AnyObject = msg_send![dialog, retain];
    DIALOGS.with(|d| {
        d.borrow_mut().insert(id, dialog);
    });
    let response: isize = msg_send![runner, runModal];
    DIALOGS.with(|d| {
        d.borrow_mut().remove(&id);
    });
    let _: () = msg_send![dialog, release];
    response
}
pub(super) unsafe fn abort_dialog(id: i32) {
    message_buttons::cancel(id);
    let dialog = DIALOGS.with(|d| d.borrow().get(&id).copied());
    if let Some(dialog) = dialog {
        let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
        let modal: *mut AnyObject = msg_send![app, modalWindow];
        if modal == dialog {
            let _: () = msg_send![app, abortModal];
        }
    }
}
pub(super) unsafe fn shutdown() {
    message_buttons::shutdown();
    let ids = DIALOGS.with(|d| d.borrow().keys().copied().collect::<Vec<_>>());
    for id in ids {
        abort_dialog(id);
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_alert(id: i32, title: *const c_char, body: *const c_char) {
    show_alert(id, title, body, None, false);
}

#[no_mangle]
pub unsafe extern "C" fn sp_message_with_severity(
    id: i32,
    title: *const c_char,
    body: *const c_char,
    confirm: i32,
    severity: i32,
) -> i32 {
    let Some(style) = message_style(severity) else {
        return -1;
    };
    if !matches!(confirm, 0 | 1) {
        return -1;
    }
    show_alert(id, title, body, Some(style), confirm != 0).map_or(-1, i32::from)
}

fn message_style(severity: i32) -> Option<NSAlertStyle> {
    match severity {
        0 => Some(NSAlertStyle::Informational),
        1 => Some(NSAlertStyle::Warning),
        2 => Some(NSAlertStyle::Critical),
        _ => None,
    }
}

unsafe fn make_alert(
    title: *const c_char,
    body: *const c_char,
    style: Option<NSAlertStyle>,
    confirm: bool,
) -> *mut AnyObject {
    let alert: *mut AnyObject = msg_send![class!(NSAlert), new];
    let title = text(title);
    let body = text(body);
    let _: () = msg_send![alert, setMessageText: &*title];
    let _: () = msg_send![alert, setInformativeText: &*body];
    if let Some(style) = style {
        let _: () = msg_send![alert, setAlertStyle: style];
    }
    if confirm {
        let ok = NSString::from_str("OK");
        let cancel = NSString::from_str("Cancel");
        let _: *mut AnyObject = msg_send![alert, addButtonWithTitle: &*ok];
        let _: *mut AnyObject = msg_send![alert, addButtonWithTitle: &*cancel];
    }
    alert
}

unsafe fn show_alert(
    id: i32,
    title: *const c_char,
    body: *const c_char,
    style: Option<NSAlertStyle>,
    confirm: bool,
) -> Option<bool> {
    if !available(id) {
        return None;
    }
    let alert = make_alert(title, body, style, confirm);
    let window: *mut AnyObject = msg_send![alert, window];
    let response = run(id, window, alert);
    let _: () = msg_send![alert, release];
    Some(response == NSAlertFirstButtonReturn)
}

#[cfg(feature = "native-probes")]
pub(in crate::macos) unsafe fn message_severity_probe() {
    use block2::RcBlock;
    use objc2::rc::Retained;
    use objc2_app_kit::{NSAlertSecondButtonReturn, NSModalPanelRunLoopMode};
    use std::{cell::Cell, rc::Rc};

    unsafe fn button_with_cell(view: *mut AnyObject, cell: *mut AnyObject) -> *mut AnyObject {
        let is_button: Bool = msg_send![view, isKindOfClass: class!(NSButton)];
        if is_button.as_bool() {
            let actual_cell: *mut AnyObject = msg_send![view, cell];
            if actual_cell == cell {
                return view;
            }
        }
        let children: *mut AnyObject = msg_send![view, subviews];
        let count: usize = msg_send![children, count];
        for index in 0..count {
            let child: *mut AnyObject = msg_send![children, objectAtIndex: index];
            let button = button_with_cell(child, cell);
            if !button.is_null() {
                return button;
            }
        }
        ptr::null_mut()
    }

    dialog_filters::probe();
    const ID: i32 = 734;
    let title = c"Sharpite alert fixture";
    let body = c"AppKit severity and response fixture";
    let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
    let loop_: *mut AnyObject = msg_send![class!(NSRunLoop), currentRunLoop];
    assert_eq!(
        sp_message_with_severity(ID, title.as_ptr(), body.as_ptr(), 0, 0),
        -1
    );
    assert_eq!(
        super::super::webview::sp_create_window(
            ID,
            title.as_ptr(),
            320,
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
    assert_eq!(
        sp_message_with_severity(ID, title.as_ptr(), body.as_ptr(), 2, 0),
        -1
    );
    assert_eq!(
        sp_message_with_severity(ID, title.as_ptr(), body.as_ptr(), 0, -1),
        -1
    );
    assert_eq!(
        sp_message_with_severity(ID, title.as_ptr(), body.as_ptr(), 0, 3),
        -1
    );

    let click_modal = |alert: *mut AnyObject,
                       choice: usize,
                       confirm: bool,
                       invoke: &dyn Fn() -> isize| {
        let observed = Rc::new(Cell::new(None));
        let ticks = Rc::new(Cell::new(0));
        let callback = RcBlock::new({
            let observed = observed.clone();
            let ticks = ticks.clone();
            move |_: *mut AnyObject| {
                let tracked = DIALOGS.with(|dialogs| dialogs.borrow().get(&ID).copied());
                let modal: *mut AnyObject = msg_send![app, modalWindow];
                if modal.is_null() || tracked != Some(modal) {
                    return;
                }
                ticks.set(ticks.get() + 1);
                if ticks.get() >= 100 {
                    let _: () = msg_send![app, abortModal];
                } else if observed.get().is_none() {
                    let (buttons, count): (*mut AnyObject, usize) = if alert.is_null() {
                        (ptr::null_mut(), 0)
                    } else {
                        let buttons: *mut AnyObject = msg_send![alert, buttons];
                        (buttons, msg_send![buttons, count])
                    };
                    let (button, count) = if choice < count {
                        (msg_send![buttons, objectAtIndex: choice], count)
                    } else if count == 0 && !confirm {
                        // The localized default may be absent from NSAlert.buttons.
                        let cell: *mut AnyObject = msg_send![modal, defaultButtonCell];
                        let content: *mut AnyObject = msg_send![modal, contentView];
                        let button = if cell.is_null() || content.is_null() {
                            ptr::null_mut()
                        } else {
                            button_with_cell(content, cell)
                        };
                        (button, 1)
                    } else {
                        (ptr::null_mut(), 0)
                    };
                    if !button.is_null() {
                        let tag: isize = msg_send![button, tag];
                        observed.set(Some((count, tag)));
                        let _: () = msg_send![button, performClick: ptr::null_mut::<AnyObject>()];
                    }
                }
            }
        });
        let timer: *mut AnyObject = msg_send![class!(NSTimer), timerWithTimeInterval: 0.02f64, repeats: Bool::YES, block: &*callback];
        assert!(!timer.is_null());
        let _: () = msg_send![loop_, addTimer: timer, forMode: NSModalPanelRunLoopMode];
        let response = invoke();
        let _: () = msg_send![timer, invalidate];
        assert!(ticks.get() < 100, "native alert required a watchdog abort");
        let (count, tag) = observed.get().expect("native alert button");
        assert_eq!(count, if confirm { 2 } else { 1 });
        assert!(available(ID), "modal tracking must clear after dismissal");
        (response, tag)
    };

    for (style, confirm, choice, expected_style) in [
        (None, false, 0usize, NSAlertStyle::Warning),
        (None, true, 1, NSAlertStyle::Warning),
        (message_style(0), false, 0, NSAlertStyle::Informational),
        (message_style(1), true, 0, NSAlertStyle::Warning),
        (message_style(2), true, 1, NSAlertStyle::Critical),
    ] {
        let alert = Retained::from_raw(make_alert(title.as_ptr(), body.as_ptr(), style, confirm))
            .expect("native alert");
        let pointer = Retained::as_ptr(&alert).cast_mut();
        let actual: NSAlertStyle = msg_send![&*alert, alertStyle];
        assert_eq!(actual, expected_style);
        let message: *mut AnyObject = msg_send![&*alert, messageText];
        let details: *mut AnyObject = msg_send![&*alert, informativeText];
        let read_text = |text: *mut AnyObject| -> *const c_char { msg_send![text, UTF8String] };
        assert_eq!(CStr::from_ptr(read_text(message)), title);
        assert_eq!(CStr::from_ptr(read_text(details)), body);

        let window: *mut AnyObject = msg_send![&*alert, window];
        let (response, tag) = click_modal(pointer, choice, confirm, &|| run(ID, window, pointer));
        let expected = match (confirm, choice) {
            (false, _) => tag,
            (true, 0) => NSAlertFirstButtonReturn,
            (true, _) => NSAlertSecondButtonReturn,
        };
        assert_eq!(
            response, expected,
            "AppKit response for {expected_style:?}, confirm={confirm}, choice={choice}, tag={tag}"
        );
        if confirm {
            let buttons: *mut AnyObject = msg_send![&*alert, buttons];
            for (index, expected) in [(0usize, c"OK"), (1, c"Cancel")] {
                let button: *mut AnyObject = msg_send![buttons, objectAtIndex: index];
                let label: *mut AnyObject = msg_send![button, title];
                assert_eq!(CStr::from_ptr(read_text(label)), expected);
            }
        }
    }
    // Both exported alert paths complete after a native dismissal. Alert
    // callers ignore the button response, unlike confirmation callers.
    click_modal(ptr::null_mut(), 0, false, &|| {
        sp_alert(ID, title.as_ptr(), body.as_ptr());
        0
    });
    let (result, _) = click_modal(ptr::null_mut(), 0, false, &|| {
        sp_message_with_severity(ID, title.as_ptr(), body.as_ptr(), 0, 2) as isize
    });
    assert!(matches!(result, 0 | 1), "native severity alert failed");
    super::super::webview::sp_close(ID);
    println!("PASS: AppKit message severity, legacy warning defaults, response buttons and modal cleanup");
}
#[no_mangle]
pub unsafe extern "C" fn sp_dialog_ex(
    id: i32,
    kind: i32,
    title: *const c_char,
    body: *const c_char,
    directory: *const c_char,
    extensions: *const c_char,
    ctx: *mut c_void,
    reply: sp_reply_fn,
) {
    dialog(id, kind, title, body, directory, extensions, None, ctx, reply);
}

#[no_mangle]
pub unsafe extern "C" fn sp_dialog_named_filters(
    id: i32,
    kind: i32,
    title: *const c_char,
    body: *const c_char,
    directory: *const c_char,
    groups: *const c_char,
    ctx: *mut c_void,
    reply: sp_reply_fn,
) {
    let Some(reply) = reply else { return };
    let filters = (!groups.is_null() && matches!(kind, SP_OPEN_FILES | SP_OPEN_FILE | SP_SAVE_FILE))
        .then(|| parse_named_filters(CStr::from_ptr(groups)))
        .flatten();
    let Some(filters) = filters else {
        reply(ctx, 500, ptr::null(), ptr::null(), 0);
        return;
    };
    dialog(id, kind, title, body, directory, ptr::null(), Some(&filters), ctx, Some(reply));
}

unsafe fn dialog(
    id: i32,
    kind: i32,
    title: *const c_char,
    body: *const c_char,
    directory: *const c_char,
    extensions: *const c_char,
    named: Option<&[NamedFilter<'_>]>,
    ctx: *mut c_void,
    reply: sp_reply_fn,
) {
    let Some(reply) = reply else {
        return;
    };
    if !available(id) {
        reply(ctx, 500, ptr::null(), ptr::null(), 0);
        return;
    }
    if kind == SP_CONFIRM {
        let accepted = show_alert(id, title, body, None, true);
        reply(
            ctx,
            if accepted == Some(true) { 200 } else { 204 },
            ptr::null(),
            ptr::null(),
            0,
        );
        return;
    }
    if !(SP_OPEN_FILES..=SP_OPEN_FOLDERS).contains(&kind) {
        reply(ctx, 500, ptr::null(), ptr::null(), 0);
        return;
    }
    let folders = kind == SP_OPEN_FOLDER || kind == SP_OPEN_FOLDERS;
    let panel: *mut AnyObject = if kind == SP_SAVE_FILE {
        msg_send![class!(NSSavePanel), savePanel]
    } else {
        msg_send![class!(NSOpenPanel), openPanel]
    };
    if kind == SP_SAVE_FILE {
        if !body.is_null() {
            let body = text(body);
            let _: () = msg_send![panel, setNameFieldStringValue: &*body];
        }
    } else {
        let _: () = msg_send![panel, setCanChooseFiles: Bool::new(kind==SP_OPEN_FILES || kind==SP_OPEN_FILE)];
        let _: () = msg_send![panel, setCanChooseDirectories: Bool::new(folders)];
        let _: () = msg_send![panel, setAllowsMultipleSelection: Bool::new(kind==SP_OPEN_FILES || kind==SP_OPEN_FOLDERS)];
    }
    if !directory.is_null() && *directory != 0 {
        let path = text(directory);
        let manager: *mut AnyObject = msg_send![class!(NSFileManager), defaultManager];
        let mut is_dir = Bool::NO;
        let exists: Bool = msg_send![manager, fileExistsAtPath: &*path, isDirectory: &mut is_dir];
        if exists.as_bool() && is_dir.as_bool() {
            let url: *mut AnyObject =
                msg_send![class!(NSURL), fileURLWithPath: &*path, isDirectory: Bool::YES];
            let _: () = msg_send![panel, setDirectoryURL: url];
        }
    }
    if !folders && !extensions.is_null() && *extensions != 0 {
        let extensions = text(extensions);
        let comma = NSString::from_str(",");
        let parts: *mut AnyObject = msg_send![&*extensions, componentsSeparatedByString: &*comma];
        let responds: Bool =
            msg_send![panel, respondsToSelector: objc2::sel!(setAllowedContentTypes:)];
        if responds.as_bool() {
            let types: *mut AnyObject = msg_send![class!(NSMutableArray), array];
            let count: usize = msg_send![parts, count];
            for i in 0..count {
                let ext: *mut AnyObject = msg_send![parts, objectAtIndex: i];
                let typ: *mut AnyObject = msg_send![class!(UTType), typeWithFilenameExtension: ext];
                if !typ.is_null() {
                    let _: () = msg_send![types, addObject: typ];
                }
            }
            let count: usize = msg_send![types, count];
            if count > 0 {
                let _: () = msg_send![panel, setAllowedContentTypes: types];
            }
        } else {
            let _: () = msg_send![panel, setAllowedFileTypes: parts];
        }
    }
    let accessory = if let Some(groups) = named {
        let Some(accessory) = dialog_filters::Accessory::install(panel, groups, kind != SP_SAVE_FILE) else {
            reply(ctx, 500, ptr::null(), ptr::null(), 0);
            return;
        };
        Some(accessory)
    } else {
        None
    };
    let title = text(title);
    let _: () = msg_send![panel, setTitle: &*title];
    let response = run(id, panel, panel);
    if response != 1 {
        drop(accessory);
        reply(ctx, 204, ptr::null(), ptr::null(), 0);
        return;
    }
    // Keep the accepted URLs alive across accessory restoration and reply
    // callbacks that may open another panel.
    let urls: Option<objc2::rc::Retained<AnyObject>> = if kind == SP_SAVE_FILE {
        let url: *mut AnyObject = msg_send![panel, URL];
        if url.is_null() {
            None
        } else {
            msg_send![class!(NSArray), arrayWithObject: url]
        }
    } else {
        msg_send![panel, URLs]
    };
    drop(accessory);
    let Some(urls) = urls else {
        reply(ctx, 500, ptr::null(), ptr::null(), 0);
        return;
    };
    let count: usize = msg_send![&*urls, count];
    for i in 0..count {
        let url: *mut AnyObject = msg_send![&*urls, objectAtIndex: i];
        let path: Option<objc2::rc::Retained<NSString>> = msg_send![url, path];
        let bytes: *const c_char = path.as_deref().map_or(ptr::null(), |path| msg_send![path, UTF8String]);
        if bytes.is_null() {
            reply(ctx, 500, ptr::null(), ptr::null(), 0);
        } else {
            reply(
                ctx,
                200,
                c"text/plain".as_ptr(),
                bytes.cast(),
                CStr::from_ptr(bytes).to_bytes().len() as i32,
            );
        }
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_dialog(
    id: i32,
    kind: i32,
    title: *const c_char,
    body: *const c_char,
    ctx: *mut c_void,
    reply: sp_reply_fn,
) {
    sp_dialog_ex(id, kind, title, body, ptr::null(), ptr::null(), ctx, reply);
}
#[no_mangle]
pub unsafe extern "C" fn sp_pick_file(id: i32, ctx: *mut c_void, reply: sp_reply_fn) {
    sp_dialog_ex(
        id,
        SP_OPEN_FILE,
        c"Open".as_ptr(),
        ptr::null(),
        ptr::null(),
        ptr::null(),
        ctx,
        reply,
    );
}
