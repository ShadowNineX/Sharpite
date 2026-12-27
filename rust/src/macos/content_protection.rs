//! Legacy AppKit sharing policy. It is not a screen-capture security boundary.
use super::entry;
use objc2::msg_send;

// AppKit's NSWindowSharingType values: none, read-only and read-write.
fn decode_sharing_type(value: usize) -> i32 {
    match value {
        0 => 1,
        1 | 2 => 0,
        _ => -1,
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_content_protection_get(id: i32) -> i32 {
    let Some(window) = entry(id) else { return -1 };
    if window.window.is_null() {
        return -1;
    }
    let sharing: usize = msg_send![window.window, sharingType];
    decode_sharing_type(sharing)
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_content_protection_set(id: i32, enabled: i32) -> i32 {
    if !(0..=1).contains(&enabled) {
        return 0;
    }
    let Some(window) = entry(id) else { return 0 };
    if window.window.is_null() {
        return 0;
    }
    let sharing: usize = if enabled != 0 { 0 } else { 1 };
    let _: () = msg_send![window.window, setSharingType: sharing];
    let current: usize = msg_send![window.window, sharingType];
    (current == sharing) as i32
}

#[cfg(test)]
mod tests {
    use super::decode_sharing_type;

    #[test]
    fn decodes_only_known_appkit_values() {
        assert_eq!(decode_sharing_type(0), 1);
        assert_eq!(decode_sharing_type(1), 0);
        assert_eq!(decode_sharing_type(2), 0);
        assert_eq!(decode_sharing_type(3), -1);
    }
}
