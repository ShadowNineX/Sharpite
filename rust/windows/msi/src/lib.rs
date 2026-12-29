//! Windows installer helpers for the Evergreen WebView2 Runtime.
mod evergreen;

use std::{ffi::OsString, os::windows::ffi::OsStringExt, path::PathBuf, process::Command, ptr};
use windows_sys::{
    w,
    Win32::{
        Foundation::{ERROR_INSTALL_FAILURE, ERROR_INVALID_PARAMETER, ERROR_SUCCESS},
        System::{
            ApplicationInstallationAndServicing::{
                MsiCloseHandle, MsiCreateRecord, MsiGetPropertyW, MsiProcessMessage,
                MsiRecordSetStringW, MsiSetPropertyW, INSTALLMESSAGE_ERROR, MSIHANDLE,
            },
            Registry::{
                RegCloseKey, RegGetValueW, RegOpenCurrentUser, HKEY, HKEY_LOCAL_MACHINE, KEY_READ,
                RRF_NOEXPAND, RRF_RT_REG_SZ, RRF_SUBKEY_WOW6432KEY, RRF_ZEROONFAILURE,
            },
        },
    },
};

/// Installs the verified Microsoft bootstrapper from a directory owned by the setup process.
///
/// # Safety
/// `directory` must point to a readable, NUL-terminated UTF-16 string. The directory
/// and its ancestors must be protected against modification by less privileged users.
#[no_mangle]
pub unsafe extern "system" fn SharpiteInstallWebView2Online(
    directory: windows_sys::core::PCWSTR,
) -> u32 {
    if directory.is_null() {
        return ERROR_INVALID_PARAMETER;
    }
    // Stock Unicode NSIS passes a string of at most 1,023 UTF-16 code units.
    let mut length = 0;
    while length < 1_024 && unsafe { *directory.add(length) } != 0 {
        length += 1;
    }
    if length == 0 || length == 1_024 {
        return ERROR_INVALID_PARAMETER;
    }
    let directory = PathBuf::from(OsString::from_wide(unsafe {
        std::slice::from_raw_parts(directory, length)
    }));
    let Ok(verified) = evergreen::stage_bootstrapper(&directory) else {
        return ERROR_INSTALL_FAILURE;
    };
    let result = Command::new(verified.path())
        .args(["/silent", "/install"])
        .current_dir(&directory)
        .status();
    drop(verified);
    result
        .ok()
        .and_then(|status| status.code())
        .map_or(ERROR_INSTALL_FAILURE, |code| code as u32)
}

type Version = [u16; 4];
const USER: &[u16] = &[b'u' as u16, b's' as u16, b'e' as u16, b'r' as u16];
const MACHINE: &[u16] = &[
    b'm' as u16,
    b'a' as u16,
    b'c' as u16,
    b'h' as u16,
    b'i' as u16,
    b'n' as u16,
    b'e' as u16,
];

fn parse_version(text: &[u16]) -> Option<Version> {
    let mut result = [0; 4];
    let mut next = 0;
    let mut positive = false;
    for (index, component) in result.iter_mut().enumerate() {
        let start = next;
        let mut number = 0u32;
        while let Some(&digit) = text.get(next) {
            if !(b'0' as u16..=b'9' as u16).contains(&digit) {
                break;
            }
            number = number * 10 + u32::from(digit - b'0' as u16);
            if number > u16::MAX as u32 {
                return None;
            }
            next += 1;
        }
        if next == start {
            return None;
        }
        *component = number as u16;
        positive |= number != 0;
        if index == 3 {
            return (positive && next == text.len()).then_some(result);
        }
        if text.get(next) != Some(&(b'.' as u16)) {
            return None;
        }
        next += 1;
    }
    None
}

fn at_least(text: &[u16], minimum: &Version) -> bool {
    parse_version(text).is_some_and(|installed| installed >= *minimum)
}

fn valid_scope(scope: &[u16]) -> bool {
    scope == USER || scope == MACHINE
}

unsafe fn meets_registration(root: HKEY, view: u32, minimum: &Version) -> bool {
    let mut value = [0u16; 64];
    let mut size = std::mem::size_of_val(&value) as u32;
    let status = RegGetValueW(
        root,
        w!("Software\\Microsoft\\EdgeUpdate\\Clients\\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"),
        w!("pv"),
        RRF_RT_REG_SZ | RRF_NOEXPAND | RRF_ZEROONFAILURE | view,
        ptr::null_mut(),
        value.as_mut_ptr().cast(),
        &mut size,
    );
    if status != ERROR_SUCCESS {
        return false;
    }
    let end = value.iter().position(|&ch| ch == 0).unwrap_or(value.len());
    at_least(&value[..end], minimum)
}

struct CurrentUserKey(HKEY);

impl CurrentUserKey {
    fn open() -> Option<Self> {
        let mut key = ptr::null_mut();
        // Deferred per-user actions can impersonate the installing user. The
        // predefined HKCU handle is cached for the process and can refer to a different user.
        let status = unsafe { RegOpenCurrentUser(KEY_READ, &mut key) };
        (status == ERROR_SUCCESS && !key.is_null()).then(|| Self(key))
    }
}

impl Drop for CurrentUserKey {
    fn drop(&mut self) {
        unsafe { RegCloseKey(self.0) };
    }
}

unsafe fn meets_requirement(scope: &[u16], minimum: &Version) -> bool {
    meets_registration(HKEY_LOCAL_MACHINE, RRF_SUBKEY_WOW6432KEY, minimum)
        || (scope == USER
            && CurrentUserKey::open().is_some_and(|key| meets_registration(key.0, 0, minimum)))
}

unsafe fn read_property<const N: usize>(
    session: MSIHANDLE,
    property: *const u16,
) -> Option<[u16; N]> {
    let mut value = [0u16; N];
    let mut capacity = N as u32;
    (MsiGetPropertyW(session, property, value.as_mut_ptr(), &mut capacity) == ERROR_SUCCESS)
        .then_some(value)
}

fn value_slice(value: &[u16]) -> &[u16] {
    &value[..value.iter().position(|&ch| ch == 0).unwrap_or(value.len())]
}

unsafe fn below_minimum(session: MSIHANDLE) -> u32 {
    let record = MsiCreateRecord(1);
    if record != 0 {
        MsiRecordSetStringW(record, 0, w!("[1]"));
        MsiRecordSetStringW(record, 1, w!("The required Microsoft Edge WebView2 Runtime version is still missing after setup. Install or update the Runtime, then retry this application setup."));
        MsiProcessMessage(session, INSTALLMESSAGE_ERROR, record);
        MsiCloseHandle(record);
    }
    ERROR_INSTALL_FAILURE
}

#[no_mangle]
pub unsafe extern "system" fn CheckWebView2Minimum(session: MSIHANDLE) -> u32 {
    let Some(scope) = read_property::<8>(session, w!("SharpiteWebView2Scope")) else {
        return ERROR_INSTALL_FAILURE;
    };
    let scope = value_slice(&scope);
    if !valid_scope(scope) {
        return ERROR_INSTALL_FAILURE;
    }
    let Some(minimum) = read_property::<24>(session, w!("SharpiteWebView2Minimum")) else {
        return ERROR_INSTALL_FAILURE;
    };
    let Some(minimum) = parse_version(value_slice(&minimum)) else {
        return ERROR_INSTALL_FAILURE;
    };
    let ready = if meets_requirement(scope, &minimum) {
        w!("1")
    } else {
        ptr::null()
    };
    if MsiSetPropertyW(session, w!("SharpiteWebView2Ready"), ready) == ERROR_SUCCESS {
        ERROR_SUCCESS
    } else {
        ERROR_INSTALL_FAILURE
    }
}

#[no_mangle]
pub unsafe extern "system" fn VerifyWebView2Minimum(session: MSIHANDLE) -> u32 {
    let Some(raw) = read_property::<32>(session, w!("CustomActionData")) else {
        return ERROR_INSTALL_FAILURE;
    };
    let raw = value_slice(&raw);
    let Some(separator) = raw.iter().position(|&ch| ch == b'|' as u16) else {
        return ERROR_INSTALL_FAILURE;
    };
    let scope = &raw[..separator];
    if !valid_scope(scope) {
        return ERROR_INSTALL_FAILURE;
    }
    let Some(minimum) = parse_version(&raw[separator + 1..]) else {
        return ERROR_INSTALL_FAILURE;
    };
    if meets_requirement(scope, &minimum) {
        ERROR_SUCCESS
    } else {
        below_minimum(session)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows_sys::Win32::{
        Security::{ImpersonateSelf, RevertToSelf, SecurityImpersonation},
        System::Registry::{RegQueryInfoKeyW, HKEY_CURRENT_USER},
    };
    fn wide(s: &str) -> Vec<u16> {
        s.encode_utf16().collect()
    }
    #[test]
    fn version_comparison_matches_native_assertions() {
        assert!(at_least(&wide("100.0.10.2"), &[99, 99, 99, 99]));
        assert!(at_least(&wide("100.00.010.002"), &[100, 0, 10, 2]));
        assert!(!at_least(&wide("99.0.9999.99"), &[100, 0, 0, 0]));
        assert!(!at_least(&wide("100.0.9.100"), &[100, 0, 10, 0]));
        assert!(!at_least(&wide("120.1.2.preview"), &[99, 0, 0, 0]));
        assert!(!at_least(&wide("65536.0.0.0"), &[1, 0, 0, 0]));
        assert!(!at_least(&wide("120.1.2"), &[1, 0, 0, 0]));
        assert!(!at_least(&wide("0.0.0.0"), &[0, 0, 0, 0]));
    }
    #[test]
    fn malformed_versions_and_scopes_are_rejected() {
        for value in [
            "",
            ".1.2.3",
            "1..2.3",
            "1.2.3.4.5",
            "1.2.3.-1",
            "1.2.3.65536",
        ] {
            assert_eq!(parse_version(&wide(value)), None, "{value}");
        }
        assert!(valid_scope(&wide("user")));
        assert!(valid_scope(&wide("machine")));
        assert!(!valid_scope(&wide("User")));
        assert!(!valid_scope(&wide("machine|user")));
    }

    #[test]
    fn opens_a_readable_current_user_handle_under_self_impersonation() {
        unsafe {
            assert_ne!(ImpersonateSelf(SecurityImpersonation), 0);
            let result = CurrentUserKey::open().map(|key| {
                let status = RegQueryInfoKeyW(
                    key.0,
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                );
                (key.0 != HKEY_CURRENT_USER, status)
            });
            assert_ne!(RevertToSelf(), 0);
            assert_eq!(result, Some((true, ERROR_SUCCESS)));
        }
    }
}
