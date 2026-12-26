//! Carbon global shortcuts; the registry is used only from the AppKit thread.
use crate::abi::{SP_HOTKEY, SP_HOTKEY_RELEASED};
use objc2::{class, msg_send, runtime::Bool};
use std::{
    cell::RefCell,
    collections::HashMap,
    ffi::{c_char, c_void, CStr, CString},
    ptr,
};

const SIGNATURE: u32 = u32::from_be_bytes(*b"SHpt");
const NOT_HANDLED: i32 = -9874;
#[repr(C)]
#[derive(Clone, Copy)]
struct HotKeyId {
    signature: u32,
    id: u32,
}
#[repr(C)]
struct EventType {
    class: u32,
    kind: u32,
}
struct HotKey {
    index: i32,
    reference: *mut c_void,
    pressed: bool,
}
#[derive(Default)]
struct State {
    entries: HashMap<u32, HotKey>,
    handler: *mut c_void,
    next: u32,
}
thread_local! { static STATE: RefCell<State> = RefCell::new(State::default()); }

#[link(name = "Carbon", kind = "framework")]
extern "C" {
    fn GetApplicationEventTarget() -> *mut c_void;
    fn InstallEventHandler(
        target: *mut c_void,
        callback: unsafe extern "C" fn(*mut c_void, *mut c_void, *mut c_void) -> i32,
        count: u32,
        kinds: *const EventType,
        data: *mut c_void,
        handler: *mut *mut c_void,
    ) -> i32;
    fn RemoveEventHandler(handler: *mut c_void) -> i32;
    fn RegisterEventHotKey(
        code: u32,
        modifiers: u32,
        id: HotKeyId,
        target: *mut c_void,
        options: u32,
        reference: *mut *mut c_void,
    ) -> i32;
    fn UnregisterEventHotKey(reference: *mut c_void) -> i32;
    fn GetEventKind(event: *mut c_void) -> u32;
    fn GetEventParameter(
        event: *mut c_void,
        name: u32,
        kind: u32,
        actual: *mut u32,
        size: u32,
        written: *mut u32,
        value: *mut c_void,
    ) -> i32;
    fn TISCopyCurrentKeyboardLayoutInputSource() -> *mut c_void;
    fn TISGetInputSourceProperty(source: *mut c_void, key: *const c_void) -> *const c_void;
    static kTISPropertyUnicodeKeyLayoutData: *const c_void;
    fn LMGetKbdType() -> u8;
    fn UCKeyTranslate(
        layout: *const c_void,
        code: u16,
        action: u16,
        modifiers: u32,
        keyboard: u32,
        options: u32,
        dead: *mut u32,
        max: usize,
        actual: *mut usize,
        chars: *mut u16,
    ) -> i32;
}
#[link(name = "CoreFoundation", kind = "framework")]
extern "C" {
    fn CFDataGetBytePtr(data: *mut c_void) -> *const u8;
    fn CFRelease(value: *mut c_void);
}

unsafe extern "C" fn changed(_: *mut c_void, event: *mut c_void, _: *mut c_void) -> i32 {
    if super::super::is_quitting() {
        return NOT_HANDLED;
    }
    let kind = GetEventKind(event);
    if kind != 5 && kind != 6 {
        return NOT_HANDLED;
    }
    let mut id = HotKeyId {
        signature: 0,
        id: 0,
    };
    if GetEventParameter(
        event,
        u32::from_be_bytes(*b"----"),
        u32::from_be_bytes(*b"hkid"),
        ptr::null_mut(),
        std::mem::size_of::<HotKeyId>() as u32,
        ptr::null_mut(),
        (&mut id as *mut HotKeyId).cast(),
    ) != 0
        || id.signature != SIGNATURE
    {
        return NOT_HANDLED;
    }
    let entry = STATE.with(|state| {
        let mut state = state.borrow_mut();
        let Some(key) = state.entries.get_mut(&id.id) else {
            return None;
        };
        let pressed = kind == 5;
        if key.pressed == pressed {
            return Some((None, pressed));
        }
        key.pressed = pressed;
        Some((Some(key.index), pressed))
    });
    let Some((index, pressed)) = entry else {
        return NOT_HANDLED;
    };
    if let Some(index) = index {
        let text = CString::new(index.to_string()).unwrap();
        super::super::emit(
            0,
            if pressed {
                SP_HOTKEY
            } else {
                SP_HOTKEY_RELEASED
            },
            text.as_ptr(),
            ptr::null(),
        );
    }
    0
}

unsafe fn letter_code(letter: u8, fallback: u32) -> u32 {
    let source = TISCopyCurrentKeyboardLayoutInputSource();
    if source.is_null() {
        return fallback;
    }
    let data = TISGetInputSourceProperty(source, kTISPropertyUnicodeKeyLayoutData);
    let mut found = fallback;
    if !data.is_null() {
        let layout: *const c_void = CFDataGetBytePtr(data.cast_mut()).cast();
        if !layout.is_null() {
            for code in 0..128u16 {
                let mut dead = 0;
                let mut length = 0;
                let mut chars = [0u16; 4];
                if UCKeyTranslate(
                    layout,
                    code,
                    0,
                    0,
                    LMGetKbdType() as u32,
                    1,
                    &mut dead,
                    4,
                    &mut length,
                    chars.as_mut_ptr(),
                ) == 0
                    && length == 1
                    && (chars[0] == letter as u16 || chars[0] == (letter + 32) as u16)
                {
                    found = code as u32;
                    break;
                }
            }
        }
    }
    CFRelease(source);
    found
}

unsafe fn key_code(key: &str) -> Option<u32> {
    const LETTERS: [u32; 26] = [
        0, 11, 8, 2, 14, 3, 5, 4, 34, 38, 40, 37, 46, 45, 31, 35, 12, 15, 1, 17, 32, 9, 13, 7, 16,
        6,
    ];
    const DIGITS: [u32; 10] = [29, 18, 19, 20, 21, 23, 22, 26, 28, 25];
    const FUNCTIONS: [u32; 20] = [
        122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103, 111, 105, 107, 113, 106, 64, 79, 80, 90,
    ];
    let bytes = key.as_bytes();
    if bytes.len() == 1 && bytes[0].is_ascii_uppercase() {
        return Some(letter_code(bytes[0], LETTERS[(bytes[0] - b'A') as usize]));
    }
    if bytes.len() == 1 && bytes[0].is_ascii_digit() {
        return Some(DIGITS[(bytes[0] - b'0') as usize]);
    }
    if bytes.first() != Some(&b'F')
        || bytes.len() < 2
        || bytes.len() > 3
        || bytes[1] == b'0'
        || !bytes[1..].iter().all(u8::is_ascii_digit)
    {
        return None;
    }
    let number: usize = key[1..].parse().ok()?;
    FUNCTIONS.get(number.checked_sub(1)?).copied()
}

#[no_mangle]
pub unsafe extern "C" fn sp_hotkey(index: i32, modifiers: i32, key: *const c_char) -> i32 {
    let main: Bool = msg_send![class!(NSThread), isMainThread];
    if !main.as_bool()
        || !super::super::is_initialized()
        || super::super::is_quitting()
        || !(0..=0xbfff).contains(&index)
    {
        return 0;
    }
    STATE.with(|state| {
        let mut state = state.borrow_mut();
        let old = state
            .entries
            .iter()
            .find_map(|(&token, item)| (item.index == index).then_some((token, item.reference)));
        if key.is_null() {
            let Some((token, reference)) = old else {
                return 0;
            };
            if UnregisterEventHotKey(reference) != 0 {
                return 0;
            }
            state.entries.remove(&token);
            return 1;
        }
        if old.is_some() || modifiers & !15 != 0 {
            return 0;
        }
        let Ok(value) = CStr::from_ptr(key).to_str() else {
            return 0;
        };
        let Some(code) = key_code(value) else {
            return 0;
        };
        let target = GetApplicationEventTarget();
        if target.is_null() {
            return 0;
        }
        if state.handler.is_null() {
            let kinds = [
                EventType {
                    class: u32::from_be_bytes(*b"keyb"),
                    kind: 5,
                },
                EventType {
                    class: u32::from_be_bytes(*b"keyb"),
                    kind: 6,
                },
            ];
            let mut handler = ptr::null_mut();
            if InstallEventHandler(
                target,
                changed,
                2,
                kinds.as_ptr(),
                ptr::null_mut(),
                &mut handler,
            ) != 0
            {
                return 0;
            }
            state.handler = handler;
        }
        loop {
            state.next = state.next.wrapping_add(1);
            if !state.entries.contains_key(&state.next) {
                break;
            }
        }
        let id = HotKeyId {
            signature: SIGNATURE,
            id: state.next,
        };
        let flags = (if modifiers & 1 != 0 { 1 << 11 } else { 0 })
            | (if modifiers & 2 != 0 { 1 << 12 } else { 0 })
            | (if modifiers & 4 != 0 { 1 << 9 } else { 0 })
            | (if modifiers & 8 != 0 { 1 << 8 } else { 0 });
        let mut reference = ptr::null_mut();
        if RegisterEventHotKey(code, flags, id, target, 0, &mut reference) != 0
            || reference.is_null()
        {
            return 0;
        }
        state.entries.insert(
            id.id,
            HotKey {
                index,
                reference,
                pressed: false,
            },
        );
        1
    })
}

pub(super) unsafe fn stop_hotkeys() {
    STATE.with(|state| {
        let mut state = state.borrow_mut();
        for (_, key) in state.entries.drain() {
            UnregisterEventHotKey(key.reference);
        }
        if !state.handler.is_null() {
            RemoveEventHandler(state.handler);
            state.handler = ptr::null_mut();
        }
    });
}
