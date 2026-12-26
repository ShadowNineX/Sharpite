//! Unix file handles handed to managed FileStream. Only validated descriptors
//! escape this module. The caller owns a successful descriptor.
#![cfg(unix)]
use std::ffi::{c_char, CStr, OsStr};
use std::fs::{symlink_metadata, OpenOptions};
use std::os::fd::IntoRawFd;
use std::os::unix::ffi::OsStrExt;
use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
use std::path::Path;

#[no_mangle]
pub unsafe extern "C" fn sp_open_regular_file(
    path: *const c_char,
    access: i32,
    create: i32,
) -> i32 {
    let append = access & 4 != 0;
    let access = access & !4;
    if path.is_null()
        || !(1..=3).contains(&access)
        || (append && access == 1)
        || !(0..=2).contains(&create)
    {
        return -1;
    }
    let path = Path::new(OsStr::from_bytes(CStr::from_ptr(path).to_bytes()));
    match symlink_metadata(path) {
        Ok(info) if info.is_file() && create != 2 => {}
        Err(e) if e.kind() == std::io::ErrorKind::NotFound && create != 0 => {}
        _ => return -1,
    }
    // Use OS creation flags to preserve read-only open-or-create. Rust's
    // OpenOptions::create requires a writable descriptor. Never truncate.
    let mut flags = libc::O_NOFOLLOW | libc::O_NONBLOCK | libc::O_CLOEXEC;
    if create != 0 {
        flags |= libc::O_CREAT;
    }
    if create == 2 {
        flags |= libc::O_EXCL;
    }
    let Ok(file) = OpenOptions::new()
        .read(access & 1 != 0)
        .write(access & 2 != 0)
        .append(append)
        .custom_flags(flags)
        .mode(0o600)
        .open(path)
    else {
        return -1;
    };
    // O_NONBLOCK prevents a swapped FIFO from waiting for a peer while we
    // inspect the actual file. Never grant writes through additional links.
    match file.metadata() {
        Ok(info) if info.is_file() && (access == 1 || info.nlink() == 1) => file.into_raw_fd(),
        _ => -1,
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_write_append(descriptor: isize, bytes: *const u8, length: i32) -> i32 {
    if length < 0 || (length != 0 && bytes.is_null()) {
        return -1;
    }
    let Ok(fd) = i32::try_from(descriptor) else {
        return -1;
    };
    let mut written = 0;
    // A positioned write could bypass O_APPEND on macOS.
    while written < length {
        let count = libc::write(
            fd,
            bytes.add(written as usize).cast(),
            (length - written) as usize,
        );
        if count < 0 && std::io::Error::last_os_error().kind() == std::io::ErrorKind::Interrupted {
            continue;
        }
        if count <= 0 {
            return -1;
        }
        written += count as i32;
    }
    written
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::CString;
    use std::fs::{self, File};
    use std::os::fd::{AsRawFd, FromRawFd};
    use std::os::unix::fs::symlink;

    #[test]
    fn append_uses_eof_and_rejects_aliases() {
        let dir = std::env::temp_dir().join(format!("sharpite-file-{}", std::process::id()));
        fs::create_dir(&dir).unwrap();
        let path = dir.join("data");
        let alias = dir.join("alias");
        let link = dir.join("link");
        let name = CString::new(path.as_os_str().as_bytes()).unwrap();
        let read = unsafe { sp_open_regular_file(name.as_ptr(), 1, 2) };
        assert!(read >= 0);
        drop(unsafe { File::from_raw_fd(read) });
        fs::write(&path, b"start").unwrap();
        let append = unsafe { sp_open_regular_file(name.as_ptr(), 7, 0) };
        assert!(append >= 0);
        let file = unsafe { File::from_raw_fd(append) };
        assert_eq!(
            unsafe { sp_write_append(file.as_raw_fd() as isize, b" end".as_ptr(), 4) },
            4
        );
        drop(file);
        assert_eq!(fs::read(&path).unwrap(), b"start end");
        fs::hard_link(&path, &alias).unwrap();
        symlink(&path, &link).unwrap();
        let link_name = CString::new(link.as_os_str().as_bytes()).unwrap();
        unsafe {
            assert_eq!(sp_open_regular_file(name.as_ptr(), 2, 0), -1);
            assert_eq!(sp_open_regular_file(name.as_ptr(), 2, 2), -1);
            assert_eq!(sp_open_regular_file(name.as_ptr(), 5, 0), -1);
            assert_eq!(sp_open_regular_file(link_name.as_ptr(), 1, 0), -1);
        }
        fs::remove_file(link).unwrap();
        fs::remove_file(alias).unwrap();
        fs::remove_file(path).unwrap();
        fs::remove_dir(dir).unwrap();
    }
}
