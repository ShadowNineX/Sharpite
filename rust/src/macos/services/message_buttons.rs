//! Owned AppKit sheets with button roles independent of their captions.
use super::{available, message_style};
use crate::macos::{entry, WindowEntry};
use block2::RcBlock;
use objc2::{
    class, msg_send,
    rc::Retained,
    runtime::{AnyObject, Bool},
    MainThreadMarker,
};
use objc2_app_kit::{
    NSAlert, NSAlertFirstButtonReturn, NSAlertSecondButtonReturn, NSAlertStyle,
    NSAlertThirdButtonReturn, NSEventModifierFlags, NSModalResponseCancel,
};
use objc2_foundation::{NSBundle, NSString};
use std::{
    cell::RefCell,
    collections::HashMap,
    ffi::{c_char, c_void, CStr},
    rc::Rc,
};

#[cfg(feature = "native-probes")]
#[path = "message_buttons_probe.rs"]
mod fixture;
#[cfg(feature = "native-probes")]
pub(in crate::macos) use fixture::run as probe;

#[derive(Clone, Copy, PartialEq, Eq)]
#[repr(i32)]
enum Role {
    Cancel = 0,
    Ok = 1,
    Yes = 2,
    No = 3,
}

impl Role {
    fn caption(self) -> &'static str {
        match self {
            Self::Cancel => "Cancel",
            Self::Ok => "OK",
            Self::Yes => "Yes",
            Self::No => "No",
        }
    }
}

fn roles(buttons: i32) -> Option<&'static [Role]> {
    match buttons {
        0 => Some(&[Role::Ok]),
        1 => Some(&[Role::Ok, Role::Cancel]),
        2 => Some(&[Role::Yes, Role::No]),
        3 => Some(&[Role::Yes, Role::No, Role::Cancel]),
        _ => None,
    }
}

fn role_for_response(roles: &[Role], response: isize) -> Role {
    let index = match response {
        response if response == NSAlertFirstButtonReturn => 0,
        response if response == NSAlertSecondButtonReturn => 1,
        response if response == NSAlertThirdButtonReturn => 2,
        _ => return Role::Cancel,
    };
    roles.get(index).copied().unwrap_or(Role::Cancel)
}

type Reply = unsafe extern "C" fn(*mut c_void, i32);

struct Sheet {
    identity: Rc<()>,
    owner: Rc<WindowEntry>,
    _alert: Retained<NSAlert>,
    window: *mut AnyObject,
    context: *mut c_void,
    reply: Reply,
}

thread_local! {
    static SHEETS: RefCell<HashMap<i32, Sheet>> = RefCell::new(HashMap::new());
}

pub(super) fn is_open(id: i32) -> bool {
    SHEETS.with_borrow(|sheets| sheets.contains_key(&id))
}

pub(super) unsafe fn cancel(id: i32) {
    let Some(sheet) = SHEETS.with_borrow_mut(|sheets| sheets.remove(&id)) else {
        return;
    };
    let attached_to: *mut AnyObject = msg_send![sheet.window, sheetParent];
    if attached_to == sheet.owner.window {
        let _: () = msg_send![sheet.owner.window, endSheet: sheet.window, returnCode: NSModalResponseCancel];
    }
    (sheet.reply)(sheet.context, Role::Cancel as i32);
}

pub(super) unsafe fn shutdown() {
    let ids = SHEETS.with_borrow(|sheets| sheets.keys().copied().collect::<Vec<_>>());
    for id in ids {
        cancel(id);
    }
}

unsafe fn read_text(value: *const c_char) -> Option<Retained<NSString>> {
    let value = (!value.is_null())
        .then(|| CStr::from_ptr(value))?
        .to_str()
        .ok()?;
    Some(NSString::from_str(value))
}

fn read_captions(captions: &CStr, count: usize) -> Option<Vec<&str>> {
    let captions: Vec<_> = captions.to_str().ok()?.splitn(count + 1, '\n').collect();
    if captions.len() != count
        || captions.iter().any(|caption| {
            caption.trim().is_empty()
                || caption.encode_utf16().count() > 128
                || caption
                    .chars()
                    .any(|c| c.is_control() || matches!(c, '\u{2028}' | '\u{2029}'))
        })
    {
        return None;
    }
    Some(captions)
}

unsafe fn build_alert(
    main: MainThreadMarker,
    title: &NSString,
    body: &NSString,
    style: NSAlertStyle,
    roles: &[Role],
    captions: Option<&[&str]>,
) -> Retained<NSAlert> {
    let alert = NSAlert::new(main);
    alert.setMessageText(title);
    alert.setInformativeText(body);
    alert.setAlertStyle(style);
    if roles == [Role::Ok] && captions.is_none() {
        // Let AppKit supply its localized implicit OK button.
        return alert;
    }
    for (index, role) in roles.iter().enumerate() {
        let caption = match captions {
            Some(captions) => NSString::from_str(captions[index]),
            None => {
                let english = NSString::from_str(role.caption());
                let key = NSString::from_str(&format!("Sharpite.MessageDialog.{}", role.caption()));
                NSBundle::mainBundle().localizedStringForKey_value_table(&key, Some(&english), None)
            }
        };
        let button = alert.addButtonWithTitle(&caption);
        let key = NSString::from_str(match role {
            Role::Cancel => "\u{1b}",
            _ if index == 0 => "\r",
            _ => "",
        });
        button.setKeyEquivalent(&key);
        button.setKeyEquivalentModifierMask(NSEventModifierFlags::empty());
    }
    alert
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_message_buttons(
    id: i32,
    title: *const c_char,
    body: *const c_char,
    severity: i32,
    buttons: i32,
    captions: *const c_char,
    context: *mut c_void,
    reply: Option<Reply>,
) -> i32 {
    let (Some(main), Some(style), Some(roles), Some(reply)) = (
        MainThreadMarker::new(),
        message_style(severity),
        roles(buttons),
        reply,
    ) else {
        return 0;
    };
    if !available(id) {
        return 0;
    }
    let Some(owner) = entry(id) else { return 0 };
    let visible: Bool = msg_send![owner.window, isVisible];
    let attached_sheet: *mut AnyObject = msg_send![owner.window, attachedSheet];
    if !visible.as_bool() || !attached_sheet.is_null() {
        return 0;
    }
    let (Some(title), Some(body)) = (read_text(title), read_text(body)) else {
        return 0;
    };
    let captions = if captions.is_null() {
        None
    } else {
        let Some(captions) = read_captions(CStr::from_ptr(captions), roles.len()) else {
            return 0;
        };
        Some(captions)
    };
    let alert = build_alert(main, &title, &body, style, roles, captions.as_deref());
    let window: *mut AnyObject = msg_send![&*alert, window];
    let identity = Rc::new(());
    let sheet = Sheet {
        identity: identity.clone(),
        owner,
        _alert: alert.clone(),
        window,
        context,
        reply,
    };
    let owner = sheet.owner.window;
    SHEETS.with_borrow_mut(|sheets| sheets.insert(id, sheet));
    let done = RcBlock::new(move |response: isize| {
        let sheet = SHEETS.with_borrow_mut(|sheets| {
            let current = sheets.get(&id)?;
            Rc::ptr_eq(&current.identity, &identity)
                .then(|| sheets.remove(&id))
                .flatten()
        });
        if let Some(sheet) = sheet {
            (sheet.reply)(sheet.context, role_for_response(roles, response) as i32);
        }
    });
    let _: () = msg_send![&*alert, beginSheetModalForWindow: owner, completionHandler: &*done];
    1
}
