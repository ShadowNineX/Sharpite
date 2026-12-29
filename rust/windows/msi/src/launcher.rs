//! Deferred MSI Type 2 executable for the online Evergreen prerequisite.
#![cfg_attr(not(test), windows_subsystem = "windows")]

mod evergreen;
mod runtime;
mod scoped_stage;

use std::{
    env,
    ffi::OsStr,
    mem::size_of,
    os::windows::{
        ffi::OsStrExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    },
    process::ExitCode,
    ptr::null_mut,
};
use windows_sys::Win32::{
    Foundation::{LocalFree, ERROR_SUCCESS},
    Security::{
        Authorization::ConvertSidToStringSidW, CheckTokenMembership, CreateWellKnownSid,
        GetTokenInformation, IsWellKnownSid, TokenElevation, TokenUser, WinInteractiveSid,
        WinLocalServiceSid, WinLocalSystemSid, WinNetworkServiceSid, WinRemoteLogonIdSid, PSID,
        SECURITY_MAX_SID_SIZE, TOKEN_ELEVATION, TOKEN_QUERY, TOKEN_USER, WELL_KNOWN_SID_TYPE,
    },
    System::{
        Registry::{
            RegCloseKey, RegOpenKeyExW, HKEY, HKEY_LOCAL_MACHINE, HKEY_USERS, KEY_READ,
            RRF_SUBKEY_WOW6432KEY,
        },
        Threading::{GetCurrentProcess, OpenProcessToken},
    },
};

use runtime::{meets_registration, parse_version, Version};
use scoped_stage::ScopedStage;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum Scope {
    User,
    Machine,
}

enum Identity {
    User { sid: String, hive: RegistryKey },
    Machine,
}

struct RegistryKey(HKEY);

impl Drop for RegistryKey {
    fn drop(&mut self) {
        unsafe { RegCloseKey(self.0) };
    }
}

#[repr(C)]
#[derive(Default)]
struct TokenUserBuffer {
    user: TOKEN_USER,
    sid: [u32; SECURITY_MAX_SID_SIZE as usize / size_of::<u32>()],
}

fn parse_arguments(mut args: impl Iterator<Item = impl AsRef<OsStr>>) -> Option<(Scope, Version)> {
    let scope = match args.next()?.as_ref().to_str()? {
        "user" => Scope::User,
        "machine" => Scope::Machine,
        _ => return None,
    };
    let value = args.next()?;
    let version = parse_version(&value.as_ref().encode_wide().collect::<Vec<_>>())?;
    args.next().is_none().then_some((scope, version))
}

impl Identity {
    fn from_process(scope: Scope) -> Option<Self> {
        let token = own_process_token()?;
        let mut user = TokenUserBuffer::default();
        let mut elevation = TOKEN_ELEVATION::default();
        let mut returned = 0;
        unsafe {
            if GetTokenInformation(
                token.as_raw_handle(),
                TokenUser,
                (&mut user as *mut TokenUserBuffer).cast(),
                size_of::<TokenUserBuffer>() as u32,
                &mut returned,
            ) == 0
                || user.user.User.Sid.is_null()
                || GetTokenInformation(
                    token.as_raw_handle(),
                    TokenElevation,
                    (&mut elevation as *mut TOKEN_ELEVATION).cast(),
                    size_of::<TOKEN_ELEVATION>() as u32,
                    &mut returned,
                ) == 0
            {
                return None;
            }
            let sid = user.user.User.Sid;
            let system = IsWellKnownSid(sid, WinLocalSystemSid) != 0;
            let elevated = elevation.TokenIsElevated != 0;
            if scope == Scope::Machine {
                return (system && elevated).then_some(Self::Machine);
            }
            if elevated
                || system
                || IsWellKnownSid(sid, WinLocalServiceSid) != 0
                || IsWellKnownSid(sid, WinNetworkServiceSid) != 0
                || !(member_of(WinInteractiveSid)? || member_of(WinRemoteLogonIdSid)?)
            {
                return None;
            }
            let sid = sid_string(sid)?;
            // Prove the exact profile hive is loaded. Predefined HKCU can fall back to .Default.
            let sid_name: Vec<u16> = sid.encode_utf16().chain([0]).collect();
            let mut hive = null_mut();
            if RegOpenKeyExW(HKEY_USERS, sid_name.as_ptr(), 0, KEY_READ, &mut hive) != ERROR_SUCCESS
                || hive.is_null()
            {
                return None;
            }
            Some(Self::User {
                sid,
                hive: RegistryKey(hive),
            })
        }
    }

    fn meets_requirement(&self, minimum: &Version) -> bool {
        unsafe {
            meets_registration(HKEY_LOCAL_MACHINE, RRF_SUBKEY_WOW6432KEY, minimum)
                || matches!(self, Self::User { hive, .. } if meets_registration(hive.0, 0, minimum))
        }
    }
}

fn own_process_token() -> Option<OwnedHandle> {
    let mut token = null_mut();
    unsafe {
        (OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) != 0 && !token.is_null())
            .then(|| OwnedHandle::from_raw_handle(token))
    }
}

// This new executable never impersonates. A null handle checks its effective
// token, using an impersonation duplicate of its own primary token.
unsafe fn member_of(kind: WELL_KNOWN_SID_TYPE) -> Option<bool> {
    let mut sid = [0u32; SECURITY_MAX_SID_SIZE as usize / size_of::<u32>()];
    let mut size = SECURITY_MAX_SID_SIZE;
    let mut member = 0;
    (CreateWellKnownSid(kind, null_mut(), sid.as_mut_ptr().cast(), &mut size) != 0
        && CheckTokenMembership(null_mut(), sid.as_mut_ptr().cast(), &mut member) != 0)
        .then_some(member != 0)
}

unsafe fn sid_string(sid: PSID) -> Option<String> {
    let mut value = null_mut();
    if ConvertSidToStringSidW(sid, &mut value) == 0 || value.is_null() {
        return None;
    }
    let result = scoped_stage::copy_wide_string(value, 192)
        .and_then(|value| String::from_utf16(&value).ok());
    LocalFree(value.cast());
    result
}

fn install(identity: Identity, minimum: &Version) -> Result<(), ()> {
    if identity.meets_requirement(minimum) {
        return Ok(());
    }
    let user_sid = match &identity {
        Identity::User { sid, .. } => Some(sid.as_str()),
        Identity::Machine => None,
    };
    let stage = ScopedStage::create(user_sid).ok_or(())?;
    let verified = evergreen::stage_bootstrapper(stage.path()).map_err(|_| ())?;
    let status = verified.install_silently().map_err(|_| ())?;
    drop(verified);
    if status.success() && identity.meets_requirement(minimum) {
        Ok(())
    } else {
        Err(())
    }
}

fn main() -> ExitCode {
    let Some((scope, minimum)) = parse_arguments(env::args_os().skip(1)) else {
        return ExitCode::FAILURE;
    };
    let Some(identity) = Identity::from_process(scope) else {
        return ExitCode::FAILURE;
    };
    if install(identity, &minimum).is_ok() {
        ExitCode::SUCCESS
    } else {
        ExitCode::FAILURE
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn accepts_only_fixed_scope_and_positive_four_part_floor() {
        assert_eq!(
            parse_arguments(["user", "0.0.0.1"].into_iter()),
            Some((Scope::User, [0, 0, 0, 1]))
        );
        assert_eq!(
            parse_arguments(["machine", "145.0.3800.50"].into_iter()),
            Some((Scope::Machine, [145, 0, 3800, 50]))
        );
        for invalid in [
            &["user"][..],
            &["automatic", "0.0.0.1"],
            &["USER", "0.0.0.1"],
            &["machine", "0.0.0.0"],
            &["user", "65536.0.0.1"],
            &["user", "1.2.3"],
            &["user", "0.0.0.1", "/silent"],
        ] {
            assert_eq!(parse_arguments(invalid.iter()), None);
        }
    }

    #[test]
    fn launcher_validates_the_real_process_token() {
        let token = own_process_token().expect("query process token");
        let mut user = TokenUserBuffer::default();
        let mut returned = 0;
        let result = unsafe {
            GetTokenInformation(
                token.as_raw_handle(),
                TokenUser,
                (&mut user as *mut TokenUserBuffer).cast(),
                size_of::<TokenUserBuffer>() as u32,
                &mut returned,
            )
        };
        assert_ne!(result, 0);
        let sid = unsafe { sid_string(user.user.User.Sid) }.unwrap();
        assert!(sid.starts_with("S-1-"));
        let machine = Identity::from_process(Scope::Machine);
        assert_eq!(machine.is_some(), sid == "S-1-5-18");
        if let Some(Identity::User { sid: observed, .. }) = Identity::from_process(Scope::User) {
            assert_eq!(observed, sid);
        }
    }

    #[test]
    #[ignore = "requires a non-elevated interactive Windows user with a loaded profile"]
    fn accepts_the_standard_interactive_user_with_loaded_profile() {
        let identity = Identity::from_process(Scope::User);
        assert!(matches!(identity, Some(Identity::User { .. })));
        assert!(Identity::from_process(Scope::Machine).is_none());
    }
}
