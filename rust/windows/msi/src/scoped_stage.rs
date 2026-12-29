use std::{
    ffi::OsString,
    fs::{self, File},
    mem::size_of,
    os::windows::{
        ffi::{OsStrExt, OsStringExt},
        io::AsRawHandle,
    },
    path::{Path, PathBuf},
    ptr::null_mut,
};
use windows_sys::{
    core::{GUID, PCWSTR},
    Win32::{
        Foundation::{LocalFree, ERROR_SUCCESS},
        Security::{
            Authorization::{
                ConvertStringSecurityDescriptorToSecurityDescriptorW, GetSecurityInfo,
                SDDL_REVISION_1, SE_FILE_OBJECT,
            },
            GetSecurityDescriptorControl, DACL_SECURITY_INFORMATION, OWNER_SECURITY_INFORMATION,
            SECURITY_ATTRIBUTES, SE_DACL_PROTECTED,
        },
        Storage::FileSystem::{CreateDirectoryW, GetVolumeInformationByHandleW, READ_CONTROL},
        System::Com::{CoCreateGuid, CoTaskMemFree},
        UI::Shell::{
            FOLDERID_LocalAppData, FOLDERID_ProgramFiles, SHGetKnownFolderPath,
            KF_FLAG_DEFAULT_PATH,
        },
    },
};

const FILE_PERSISTENT_ACLS: u32 = 8;
const SYSTEM_SID: &str = "S-1-5-18";

pub(crate) struct ScopedStage {
    path: PathBuf,
    directory: Option<File>,
    _parents: Vec<File>,
}

impl ScopedStage {
    pub(crate) fn create(user: Option<&str>) -> Option<Self> {
        let parent = known_folder(if user.is_some() {
            &FOLDERID_LocalAppData
        } else {
            &FOLDERID_ProgramFiles
        })?;
        Self::create_under(&parent, user)
    }

    fn create_under(parent: &Path, user: Option<&str>) -> Option<Self> {
        let parents = crate::evergreen::lock_staging_directory(parent).ok()?;
        if !has_persistent_acls(parents.last()?) {
            return None;
        }
        let mut guid = GUID::default();
        if unsafe { CoCreateGuid(&mut guid) } != 0 {
            return None;
        }
        let path = parent.join(format!(
            "Sharpite-WebView2-{:08x}{:04x}{:04x}{:016x}",
            guid.data1,
            guid.data2,
            guid.data3,
            u64::from_be_bytes(guid.data4)
        ));
        let owner = user.unwrap_or(SYSTEM_SID);
        let mut descriptor =
            format!("O:{owner}D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;RC;;;OW)");
        if let Some(user) = user {
            descriptor.push_str(&format!("(A;OICI;FA;;;{user})"));
        }
        if !create_private_directory(&path, &descriptor) {
            return None;
        }

        let directory = crate::evergreen::lock_directory_with_access(&path, READ_CONTROL).ok()?;
        let protected = owned_directory_protection(&directory, owner)?;
        let stage = Self {
            path,
            directory: Some(directory),
            _parents: parents,
        };
        // A failed check still removes the exact empty directory once ownership is established.
        // Leave an ambiguous path alone if opening it or proving its owner fails.
        protected.then_some(stage)
    }

    pub(crate) fn path(&self) -> &Path {
        &self.path
    }
}

impl Drop for ScopedStage {
    fn drop(&mut self) {
        // Close only our directory handle. Keep the parent chain fixed while removing the empty leaf.
        self.directory.take();
        let _ = fs::remove_dir(&self.path);
    }
}

fn known_folder(folder: &GUID) -> Option<PathBuf> {
    let mut value = null_mut();
    unsafe {
        let status =
            SHGetKnownFolderPath(folder, KF_FLAG_DEFAULT_PATH as u32, null_mut(), &mut value);
        let path = if status == 0 && !value.is_null() {
            copy_wide_string(value, 32_768).map(|value| PathBuf::from(OsString::from_wide(&value)))
        } else {
            None
        };
        CoTaskMemFree(value.cast());
        path
    }
}

fn has_persistent_acls(directory: &File) -> bool {
    let mut flags = 0;
    unsafe {
        GetVolumeInformationByHandleW(
            directory.as_raw_handle(),
            null_mut(),
            0,
            null_mut(),
            null_mut(),
            &mut flags,
            null_mut(),
            0,
        ) != 0
            && flags & FILE_PERSISTENT_ACLS != 0
    }
}

fn create_private_directory(path: &Path, sddl: &str) -> bool {
    let mut descriptor = null_mut();
    let sddl: Vec<u16> = sddl.encode_utf16().chain([0]).collect();
    let path: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
    unsafe {
        if ConvertStringSecurityDescriptorToSecurityDescriptorW(
            sddl.as_ptr(),
            SDDL_REVISION_1,
            &mut descriptor,
            null_mut(),
        ) == 0
            || descriptor.is_null()
        {
            return false;
        }
        let attributes = SECURITY_ATTRIBUTES {
            nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: descriptor,
            bInheritHandle: 0,
        };
        let created = CreateDirectoryW(path.as_ptr(), &attributes) != 0;
        LocalFree(descriptor);
        created
    }
}

fn owned_directory_protection(directory: &File, owner: &str) -> Option<bool> {
    let mut actual_owner = null_mut();
    let mut descriptor = null_mut();
    let mut control = 0;
    let mut revision = 0;
    unsafe {
        if GetSecurityInfo(
            directory.as_raw_handle(),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            &mut actual_owner,
            null_mut(),
            null_mut(),
            null_mut(),
            &mut descriptor,
        ) != ERROR_SUCCESS
            || descriptor.is_null()
        {
            return None;
        }
        let owned =
            !actual_owner.is_null() && crate::sid_string(actual_owner).as_deref() == Some(owner);
        let protected = GetSecurityDescriptorControl(descriptor, &mut control, &mut revision) != 0
            && control & SE_DACL_PROTECTED != 0;
        LocalFree(descriptor);
        owned.then_some(protected)
    }
}

/// Copies a NUL-terminated string returned by a Win32 API, within its documented limit.
pub(crate) unsafe fn copy_wide_string(value: PCWSTR, max: usize) -> Option<Vec<u16>> {
    let mut length = 0;
    while length < max && unsafe { *value.add(length) } != 0 {
        length += 1;
    }
    (length != 0 && length < max)
        .then(|| unsafe { std::slice::from_raw_parts(value, length) }.to_vec())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{own_process_token, sid_string, TokenUserBuffer};
    use windows_sys::Win32::Security::{GetTokenInformation, TokenUser};

    #[test]
    #[ignore = "requires an isolated local directory owned by the test process"]
    fn creates_only_its_protected_directory_and_removes_it_after_use() {
        let parent = PathBuf::from(std::env::var_os("SHARPITE_EVERGREEN_TEST_STAGE").unwrap());
        let token = own_process_token().unwrap();
        let mut user = TokenUserBuffer::default();
        let mut returned = 0;
        let sid = unsafe {
            assert_ne!(
                GetTokenInformation(
                    token.as_raw_handle(),
                    TokenUser,
                    (&mut user as *mut TokenUserBuffer).cast(),
                    size_of::<TokenUserBuffer>() as u32,
                    &mut returned,
                ),
                0
            );
            sid_string(user.user.User.Sid).unwrap()
        };
        let stage = ScopedStage::create_under(&parent, Some(&sid)).expect("create private stage");
        let path = stage.path().to_owned();
        assert_eq!(path.parent(), Some(parent.as_path()));
        assert_eq!(
            owned_directory_protection(stage.directory.as_ref().unwrap(), &sid),
            Some(true)
        );
        assert!(fs::rename(&path, parent.join("renamed")).is_err());
        drop(stage);
        assert!(!path.exists());
        assert!(parent.is_dir());
    }
}
