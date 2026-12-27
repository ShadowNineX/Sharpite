use super::entry;
use objc2::{msg_send, runtime::Bool, sel};

#[no_mangle]
pub unsafe extern "C" fn sp_mac_web_inspector_get(id: i32) -> i32 {
    let Some(window) = entry(id) else { return -1 };
    if window.view.is_null() {
        return -1;
    }
    let available: Bool = msg_send![window.view, respondsToSelector: sel!(isInspectable)];
    if !available.as_bool() {
        return -1;
    }
    let enabled: Bool = msg_send![window.view, isInspectable];
    enabled.as_bool() as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_web_inspector_set(id: i32, enabled: i32) -> i32 {
    let Some(window) = entry(id) else { return 0 };
    if window.view.is_null() || !matches!(enabled, 0 | 1) {
        return 0;
    }
    let available: Bool = msg_send![window.view, respondsToSelector: sel!(setInspectable:)];
    if !available.as_bool() {
        return 0;
    }
    let _: () = msg_send![window.view, setInspectable: Bool::new(enabled == 1)];
    (sp_mac_web_inspector_get(id) == enabled) as i32
}
