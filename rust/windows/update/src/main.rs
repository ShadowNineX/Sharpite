#![windows_subsystem = "windows"]
//! Updater helper: the staged payload remains handle-locked through verification and use.
use std::{
    ffi::{OsStr, OsString},
    mem::{size_of, zeroed},
    os::windows::ffi::{OsStrExt, OsStringExt},
    path::{Path, PathBuf},
    ptr::{null, null_mut},
};
use windows_sys::{
    w,
    Win32::{
        Foundation::*,
        Globalization::*,
        Security::Cryptography::*,
        Security::{Authorization::*, *},
        Storage::FileSystem::*,
        System::{
            Com::*, Environment::*, LibraryLoader::*, Pipes::*, SystemInformation::*, Threading::*,
            IO::*,
        },
        UI::{Shell::*, WindowsAndMessaging::*},
    },
};

fn wide(value: impl AsRef<OsStr>) -> Vec<u16> {
    value.as_ref().encode_wide().chain([0]).collect()
}
fn raw(value: impl AsRef<OsStr>) -> Vec<u16> {
    value.as_ref().encode_wide().collect()
}
fn error() -> u32 {
    unsafe { GetLastError() }
}
struct Handle(HANDLE);
impl Handle {
    unsafe fn new(value: HANDLE) -> Option<Self> {
        if value.is_null() || value == INVALID_HANDLE_VALUE {
            None
        } else {
            Some(Self(value))
        }
    }
    fn get(&self) -> HANDLE {
        self.0
    }
}
impl Drop for Handle {
    fn drop(&mut self) {
        unsafe {
            CloseHandle(self.0);
        }
    }
}
struct MutexOwner(HANDLE);
impl Drop for MutexOwner {
    fn drop(&mut self) {
        unsafe {
            ReleaseMutex(self.0);
        }
    }
}

fn quote(value: &[u16]) -> Vec<u16> {
    let mut out = vec![b'"' as u16];
    let mut slashes = 0usize;
    for &c in value {
        if c == b'\\' as u16 {
            slashes += 1;
            continue;
        }
        let count = if c == b'"' as u16 {
            slashes * 2 + 1
        } else {
            slashes
        };
        out.extend(std::iter::repeat(b'\\' as u16).take(count));
        out.push(c);
        slashes = 0;
    }
    out.extend(std::iter::repeat(b'\\' as u16).take(slashes * 2));
    out.push(b'"' as u16);
    out
}
fn read_number(s: &OsStr) -> Option<u64> {
    let chars = raw(s);
    if chars.is_empty() {
        return None;
    }
    chars.into_iter().try_fold(0u64, |n, c| {
        if (b'0' as u16..=b'9' as u16).contains(&c) {
            n.checked_mul(10)?.checked_add((c - b'0' as u16) as u64)
        } else {
            None
        }
    })
}
unsafe fn create_file(
    path: &Path,
    access: u32,
    sharing: u32,
    mode: u32,
    flags: u32,
) -> Option<Handle> {
    Handle::new(CreateFileW(
        wide(path).as_ptr(),
        access,
        sharing,
        null(),
        mode,
        flags,
        null_mut(),
    ))
}
unsafe fn write_result(path: &Path, contents: &[u8]) -> bool {
    let Some(file) = create_file(
        path,
        GENERIC_WRITE,
        FILE_SHARE_READ,
        CREATE_NEW,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,
    ) else {
        return false;
    };
    let mut written = 0;
    WriteFile(
        file.get(),
        contents.as_ptr(),
        contents.len() as u32,
        &mut written,
        null_mut(),
    ) != 0
        && written as usize == contents.len()
}
unsafe fn finish(dir: &Path, stage: &str, code: u32) -> i32 {
    let pending = dir.join("result.pending");
    let result = dir.join("result.json");
    let content = format!("{{\"stage\":\"{stage}\",\"code\":{code}}}");
    if write_result(&pending, content.as_bytes()) {
        MoveFileW(wide(pending).as_ptr(), wide(result).as_ptr());
    }
    i32::from(code != 0)
}
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
struct Identity {
    volume: u64,
    index: u64,
    last_write: u64,
    size: u64,
}
fn combine(high: u32, low: u32) -> u64 {
    ((high as u64) << 32) | low as u64
}
unsafe fn identity(file: HANDLE) -> Option<Identity> {
    let mut info: BY_HANDLE_FILE_INFORMATION = zeroed();
    if GetFileInformationByHandle(file, &mut info) == 0
        || info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY) != 0
    {
        return None;
    }
    Some(Identity {
        volume: info.dwVolumeSerialNumber as u64,
        index: combine(info.nFileIndexHigh, info.nFileIndexLow),
        last_write: combine(
            info.ftLastWriteTime.dwHighDateTime,
            info.ftLastWriteTime.dwLowDateTime,
        ),
        size: combine(info.nFileSizeHigh, info.nFileSizeLow),
    })
}
unsafe fn verify(file: HANDLE, expected: &OsStr) -> bool {
    if identity(file).is_none() {
        return false;
    }
    let mut algorithm: BCRYPT_ALG_HANDLE = null_mut();
    if BCryptOpenAlgorithmProvider(&mut algorithm, BCRYPT_SHA256_ALGORITHM, null(), 0) < 0 {
        return false;
    }
    let mut hash: BCRYPT_HASH_HANDLE = null_mut();
    let mut ok = BCryptCreateHash(algorithm, &mut hash, null_mut(), 0, null(), 0, 0) >= 0;
    let mut buffer = [0u8; 65536];
    while ok {
        let mut count = 0;
        if ReadFile(
            file,
            buffer.as_mut_ptr(),
            buffer.len() as u32,
            &mut count,
            null_mut(),
        ) == 0
        {
            ok = false;
            break;
        }
        if count == 0 {
            break;
        }
        ok = BCryptHashData(hash, buffer.as_ptr(), count, 0) >= 0;
    }
    let mut digest = [0u8; 32];
    if ok {
        ok = BCryptFinishHash(hash, digest.as_mut_ptr(), digest.len() as u32, 0) >= 0;
    }
    if !hash.is_null() {
        BCryptDestroyHash(hash);
    }
    BCryptCloseAlgorithmProvider(algorithm, 0);
    if !ok {
        return false;
    }
    let hex = b"0123456789ABCDEF";
    let mut actual = Vec::with_capacity(64);
    for byte in digest {
        actual.push(hex[(byte >> 4) as usize] as u16);
        actual.push(hex[(byte & 15) as usize] as u16);
    }
    actual == raw(expected)
}
unsafe fn launch(
    executable: &OsStr,
    dir: &OsStr,
    args: &[OsString],
) -> Result<PROCESS_INFORMATION, u32> {
    let exe = wide(executable);
    let directory = wide(dir);
    let mut command = quote(&raw(executable));
    for arg in args {
        command.push(b' ' as u16);
        command.extend(quote(&raw(arg)));
    }
    command.push(0);
    let mut start: STARTUPINFOW = zeroed();
    start.cb = size_of::<STARTUPINFOW>() as u32;
    let mut process: PROCESS_INFORMATION = zeroed();
    if CreateProcessW(
        exe.as_ptr(),
        command.as_mut_ptr(),
        null(),
        null(),
        0,
        0,
        null(),
        directory.as_ptr(),
        &start,
        &mut process,
    ) == 0
    {
        return Err(error());
    }
    CloseHandle(process.hThread);
    process.hThread = null_mut();
    Ok(process)
}
unsafe fn restart(args: &[OsString], first: usize) -> u32 {
    match launch(&args[6], &args[7], &args[first..]) {
        Ok(process) => {
            if let Some(_p) = Handle::new(process.hProcess) {}
            ERROR_SUCCESS
        }
        Err(e) => e,
    }
}
unsafe fn install(package: &Path, msi: bool) -> (u32, bool) {
    let mut executable = package.to_path_buf();
    let mut arguments = Vec::new();
    if msi {
        let mut system = [0u16; 260];
        let count = GetSystemDirectoryW(system.as_mut_ptr(), system.len() as u32) as usize;
        if count == 0 || count >= system.len() {
            return (ERROR_PATH_NOT_FOUND, false);
        }
        executable = PathBuf::from(OsString::from_wide(&system[..count])).join("msiexec.exe");
        arguments.extend("/i ".encode_utf16());
        arguments.extend(quote(&raw(package)));
        arguments.extend(" /passive /norestart".encode_utf16());
    }
    arguments.push(0);
    let exe = wide(&executable);
    let dir = wide(package.parent().unwrap_or(Path::new("")));
    let mut start: SHELLEXECUTEINFOW = zeroed();
    start.cbSize = size_of::<SHELLEXECUTEINFOW>() as u32;
    start.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
    start.lpVerb = w!("open");
    start.lpFile = exe.as_ptr();
    start.lpParameters = arguments.as_ptr();
    start.lpDirectory = dir.as_ptr();
    start.nShow = SW_SHOWNORMAL;
    if ShellExecuteExW(&mut start) == 0 {
        return (error(), false);
    }
    let Some(process) = Handle::new(start.hProcess) else {
        return (ERROR_INVALID_HANDLE, false);
    };
    if WaitForSingleObject(process.get(), INFINITE) != WAIT_OBJECT_0 {
        return (error(), true);
    }
    let mut code = 0;
    if GetExitCodeProcess(process.get(), &mut code) == 0 {
        (error(), true)
    } else {
        (code, true)
    }
}
unsafe fn parent_image(parent: HANDLE, target: &OsStr) -> bool {
    let mut name = vec![0u16; 32768];
    let mut len = name.len() as u32;
    QueryFullProcessImageNameW(parent, 0, name.as_mut_ptr(), &mut len) != 0
        && CompareStringOrdinal(name.as_ptr(), len as i32, wide(target).as_ptr(), -1, 1)
            == CSTR_EQUAL
}
unsafe fn preserve_permissions(original: HANDLE, replacement: HANDLE) -> u32 {
    let mut acl: *mut ACL = null_mut();
    let mut security: PSECURITY_DESCRIPTOR = null_mut();
    let mut e = GetSecurityInfo(
        original,
        SE_FILE_OBJECT,
        DACL_SECURITY_INFORMATION,
        null_mut(),
        null_mut(),
        &mut acl,
        null_mut(),
        &mut security,
    );
    if e != 0 {
        return e;
    }
    let mut control = 0u16;
    let mut revision = 0;
    if GetSecurityDescriptorControl(security, &mut control, &mut revision) == 0 {
        e = error();
    } else {
        let protection = if control & SE_DACL_PROTECTED != 0 {
            PROTECTED_DACL_SECURITY_INFORMATION
        } else {
            UNPROTECTED_DACL_SECURITY_INFORMATION
        };
        e = SetSecurityInfo(
            replacement,
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION | protection,
            null_mut(),
            null_mut(),
            acl,
            null_mut(),
        );
    }
    LocalFree(security);
    e
}
unsafe fn replace_by_handle(source: HANDLE, destination: &Path) -> u32 {
    let name = raw(destination);
    let Some(bytes) = name
        .len()
        .checked_mul(2)
        .and_then(|v| u32::try_from(v).ok())
    else {
        return ERROR_INVALID_PARAMETER;
    };
    // The structure needs pointer alignment; extra u16 storage holds the variable-length name.
    let base = size_of::<FILE_RENAME_INFO>();
    let Some(total) = base
        .checked_add(bytes as usize)
        .and_then(|v| u32::try_from(v).ok())
    else {
        return ERROR_INVALID_PARAMETER;
    };
    let words = (total as usize + size_of::<usize>() - 1) / size_of::<usize>();
    let mut storage = vec![0usize; words];
    let info = storage.as_mut_ptr().cast::<FILE_RENAME_INFO>();
    (*info).Anonymous.Flags = 3;
    (*info).FileNameLength = bytes;
    std::ptr::copy_nonoverlapping(
        name.as_ptr(),
        std::ptr::addr_of_mut!((*info).FileName).cast::<u16>(),
        name.len(),
    );
    let deadline = GetTickCount64().saturating_add(10000);
    loop {
        if SetFileInformationByHandle(source, FileRenameInfoEx, info.cast(), total) != 0 {
            return ERROR_SUCCESS;
        }
        let e = error();
        if !matches!(
            e,
            ERROR_SHARING_VIOLATION | ERROR_LOCK_VIOLATION | ERROR_ACCESS_DENIED
        ) || GetTickCount64() >= deadline
        {
            return e;
        }
        Sleep(100);
    }
}
unsafe fn wait_pipe(
    pipe: HANDLE,
    operation: &mut OVERLAPPED,
    child: HANDLE,
    timeout: u32,
    count: &mut u32,
) -> u32 {
    let handles = [operation.hEvent, child];
    let wait = WaitForMultipleObjects(2, handles.as_ptr(), 0, timeout);
    if wait == WAIT_OBJECT_0 && GetOverlappedResult(pipe, operation, count, 0) != 0 {
        return ERROR_SUCCESS;
    }
    let e = if wait == WAIT_TIMEOUT {
        ERROR_TIMEOUT
    } else if wait == WAIT_OBJECT_0 + 1 {
        ERROR_PROCESS_ABORTED
    } else {
        error()
    };
    CancelIoEx(pipe, operation);
    GetOverlappedResult(pipe, operation, count, 1);
    e
}
unsafe fn wait_ready(pipe: HANDLE, child: &PROCESS_INFORMATION, expected: &[u8]) -> u32 {
    let deadline = GetTickCount64().saturating_add(45000);
    let Some(event) = Handle::new(CreateEventW(null(), 1, 0, null())) else {
        return error();
    };
    let mut op: OVERLAPPED = zeroed();
    op.hEvent = event.get();
    let mut count = 0;
    if ConnectNamedPipe(pipe, &mut op) == 0 {
        let e = error();
        if e == ERROR_IO_PENDING {
            let e = wait_pipe(pipe, &mut op, child.hProcess, 45000, &mut count);
            if e != 0 {
                return e;
            }
        } else if e != ERROR_PIPE_CONNECTED {
            return e;
        }
    }
    let mut pid = 0;
    if GetNamedPipeClientProcessId(pipe, &mut pid) == 0 || pid != child.dwProcessId {
        return ERROR_INVALID_DATA;
    }
    let mut message = vec![0u8; expected.len() + 1];
    let mut read: OVERLAPPED = zeroed();
    read.hEvent = event.get();
    ResetEvent(event.get());
    if ReadFile(
        pipe,
        message.as_mut_ptr(),
        message.len() as u32,
        &mut count,
        &mut read,
    ) == 0
    {
        let e = error();
        if e != ERROR_IO_PENDING {
            return e;
        }
        let timeout = deadline
            .saturating_sub(GetTickCount64())
            .min(u32::MAX as u64) as u32;
        let e = wait_pipe(pipe, &mut read, child.hProcess, timeout, &mut count);
        if e != 0 {
            return e;
        }
    }
    if count as usize == expected.len() && &message[..count as usize] == expected {
        ERROR_SUCCESS
    } else {
        ERROR_INVALID_DATA
    }
}
unsafe fn still_installed(target: &Path, expected: Identity) -> bool {
    create_file(
        target,
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_DELETE,
        OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT,
    )
    .is_some_and(|f| identity(f.get()) == Some(expected))
}
unsafe fn leave_unchanged(
    dir: &Path,
    target: &Path,
    expected: Identity,
    args: &[OsString],
    stage: &str,
    failure: u32,
) -> i32 {
    if !still_installed(target, expected) {
        return finish(dir, "target-changed", ERROR_INVALID_DATA);
    }
    let e = restart(args, 14);
    if e != 0 {
        return finish(dir, "restart-original", e);
    }
    finish(dir, stage, failure)
}
fn portable_parts(
    dir: &Path,
    target: &Path,
    app: &OsStr,
    version: &OsStr,
) -> Option<(String, Vec<u8>)> {
    let name = dir.file_name()?.to_str()?;
    let nonce = name.strip_prefix(".sharpite-win-update-")?;
    if nonce.len() != 32
        || !nonce
            .bytes()
            .all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c))
    {
        return None;
    }
    // The caller compares the parent directories with Windows ordinal case-insensitive semantics.
    target.parent()?;
    dir.parent()?;
    let app = app.to_str()?;
    let version = version.to_str()?;
    if app.is_empty()
        || app.len() > 200
        || !app
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || b"._-".contains(&c))
        || version.is_empty()
        || version.len() > 128
        || !version
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || b".+-".contains(&c))
    {
        return None;
    }
    Some((nonce.to_string(), format!("{app}\n{version}").into_bytes()))
}
unsafe fn replace_portable(dir: &Path, original: Identity, args: &[OsString]) -> i32 {
    let target = Path::new(&args[6]);
    let Some((nonce, expected)) = portable_parts(dir, target, &args[8], &args[9]) else {
        return finish(dir, "arguments", ERROR_INVALID_PARAMETER);
    };
    let parent_dir = wide(dir.parent().unwrap_or(Path::new("")));
    let target_dir = wide(target.parent().unwrap_or(Path::new("")));
    if CompareStringOrdinal(parent_dir.as_ptr(), -1, target_dir.as_ptr(), -1, 1) != CSTR_EQUAL {
        return finish(dir, "arguments", ERROR_INVALID_PARAMETER);
    }
    let pipe_name = wide(format!(r"\\.\pipe\sharpite-win-{nonce}"));
    let Some(pipe) = Handle::new(CreateNamedPipeW(
        pipe_name.as_ptr(),
        PIPE_ACCESS_INBOUND | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_REJECT_REMOTE_CLIENTS,
        1,
        0,
        512,
        0,
        null(),
    )) else {
        return finish(dir, "readiness-pipe", error());
    };
    let package = dir.join("package.exe");
    let backup = dir.join("previous.exe");
    let Some(existing) = create_file(
        target,
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_DELETE,
        OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT,
    ) else {
        return finish(dir, "target-changed", ERROR_INVALID_DATA);
    };
    if identity(existing.get()) != Some(original) {
        return finish(dir, "target-changed", ERROR_INVALID_DATA);
    }
    let Some(staged) = create_file(
        &package,
        GENERIC_READ | DELETE | WRITE_DAC,
        FILE_SHARE_READ | FILE_SHARE_DELETE,
        OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN,
    ) else {
        return leave_unchanged(dir, target, original, args, "verify", ERROR_INVALID_DATA);
    };
    if !verify(staged.get(), &args[4]) {
        return leave_unchanged(dir, target, original, args, "verify", ERROR_INVALID_DATA);
    }
    let Some(replacement) = identity(staged.get()) else {
        return leave_unchanged(
            dir,
            target,
            original,
            args,
            "staging",
            ERROR_NOT_SAME_DEVICE,
        );
    };
    if replacement.volume != original.volume {
        return leave_unchanged(
            dir,
            target,
            original,
            args,
            "staging",
            ERROR_NOT_SAME_DEVICE,
        );
    }
    let e = preserve_permissions(existing.get(), staged.get());
    if e != 0 {
        return leave_unchanged(dir, target, original, args, "permissions", e);
    }
    if CreateHardLinkW(wide(&backup).as_ptr(), wide(target).as_ptr(), null()) == 0 {
        return leave_unchanged(dir, target, original, args, "backup", error());
    }
    let Some(saved) = create_file(
        &backup,
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_DELETE,
        OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT,
    ) else {
        return finish(dir, "target-changed", ERROR_INVALID_DATA);
    };
    if identity(saved.get()) != Some(original) || !still_installed(target, original) {
        return finish(dir, "target-changed", ERROR_INVALID_DATA);
    }
    let e = replace_by_handle(staged.get(), target);
    if e != 0 {
        return leave_unchanged(dir, target, original, args, "replace", e);
    }
    drop(staged);
    drop(existing);
    let mut child_process: PROCESS_INFORMATION = zeroed();
    let mut e;
    if SetEnvironmentVariableW(w!("SHARPITE_WINDOWS_UPDATE_READY"), wide(&nonce).as_ptr()) == 0 {
        e = error();
    } else {
        match launch(&args[6], &args[7], &args[14..]) {
            Ok(process) => {
                child_process = process;
                e = 0;
            }
            Err(code) => e = code,
        };
        SetEnvironmentVariableW(w!("SHARPITE_WINDOWS_UPDATE_READY"), null());
    }
    let child = Handle::new(child_process.hProcess);
    if e == 0 {
        e = wait_ready(pipe.get(), &child_process, &expected);
    }
    if e == 0 {
        return finish(dir, "complete", 0);
    }
    drop(pipe);
    if let Some(child) = child {
        if WaitForSingleObject(child.get(), 0) == WAIT_TIMEOUT {
            TerminateProcess(child.get(), ERROR_PROCESS_ABORTED);
        }
        if WaitForSingleObject(child.get(), 5000) != WAIT_OBJECT_0 {
            return finish(dir, "rollback-stop", e);
        }
        drop(child);
    }
    let Some(failed) = create_file(
        target,
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_DELETE,
        OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT,
    ) else {
        return finish(dir, "rollback-target", ERROR_INVALID_DATA);
    };
    let Some(previous) = create_file(
        &backup,
        GENERIC_READ | DELETE,
        FILE_SHARE_READ | FILE_SHARE_DELETE,
        OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT,
    ) else {
        return finish(dir, "rollback-target", ERROR_INVALID_DATA);
    };
    if identity(failed.get()) != Some(replacement) || identity(previous.get()) != Some(original) {
        return finish(dir, "rollback-target", ERROR_INVALID_DATA);
    }
    let recovery = replace_by_handle(previous.get(), target);
    if recovery != 0 {
        return finish(dir, "rollback", recovery);
    }
    drop(previous);
    drop(failed);
    let relaunch = restart(args, 14);
    if relaunch != 0 {
        return finish(dir, "rollback-restart", relaunch);
    }
    finish(dir, "rolled-back", e)
}
unsafe fn apply(dir: &Path, args: &[OsString]) -> i32 {
    let kind = &args[1];
    let portable = kind == "portable";
    if kind != "msi" && kind != "exe" && !portable {
        return finish(dir, "arguments", ERROR_INVALID_PARAMETER);
    }
    let Some(pid) = read_number(&args[2]).filter(|&v| v > 0 && v <= u32::MAX as u64) else {
        return finish(dir, "arguments", ERROR_INVALID_PARAMETER);
    };
    let Some(created) = read_number(&args[3]).filter(|&v| v > 0) else {
        return finish(dir, "arguments", ERROR_INVALID_PARAMETER);
    };
    if raw(&args[4]).len() != 64
        || raw(&args[5]).len() != 32
        || !Path::new(&args[6]).is_absolute()
        || !Path::new(&args[7]).is_absolute()
    {
        return finish(dir, "arguments", ERROR_INVALID_PARAMETER);
    }
    let mut gate_name: Vec<u16> = "Local\\SharpiteInstaller-".encode_utf16().collect();
    gate_name.extend(raw(&args[5]));
    gate_name.push(0);
    let Some(gate) = Handle::new(CreateMutexW(null(), 0, gate_name.as_ptr())) else {
        return finish(dir, "lock", error());
    };
    let acquired = WaitForSingleObject(gate.get(), 0);
    if acquired != WAIT_OBJECT_0 && acquired != WAIT_ABANDONED {
        return finish(
            dir,
            "lock",
            if acquired == WAIT_TIMEOUT {
                ERROR_BUSY
            } else {
                error()
            },
        );
    }
    let _ownership = MutexOwner(gate.get());
    let Some(parent) = Handle::new(OpenProcess(
        SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION,
        0,
        pid as u32,
    )) else {
        return finish(dir, "parent", error());
    };
    let (mut start, mut exit, mut kernel, mut user) = (zeroed(), zeroed(), zeroed(), zeroed());
    if GetProcessTimes(parent.get(), &mut start, &mut exit, &mut kernel, &mut user) == 0 {
        return finish(dir, "parent", error());
    }
    if combine(start.dwHighDateTime, start.dwLowDateTime) != created {
        return finish(dir, "parent", ERROR_INVALID_PARAMETER);
    }
    let original = if portable {
        if args.len() < 14 || !parent_image(parent.get(), &args[6]) {
            return finish(dir, "target", ERROR_INVALID_PARAMETER);
        }
        let (Some(volume), Some(index), Some(last_write), Some(size)) = (
            read_number(&args[10]),
            read_number(&args[11]),
            read_number(&args[12]),
            read_number(&args[13]),
        ) else {
            return finish(dir, "target", ERROR_INVALID_PARAMETER);
        };
        Some(Identity {
            volume,
            index,
            last_write,
            size,
        })
    } else {
        None
    };
    if !write_result(&dir.join("ready"), b"") {
        return finish(dir, "handoff", error());
    }
    let wait = WaitForSingleObject(parent.get(), 120000);
    if wait != WAIT_OBJECT_0 {
        return finish(
            dir,
            "parent",
            if wait == WAIT_TIMEOUT {
                ERROR_TIMEOUT
            } else {
                error()
            },
        );
    }
    let mut code = 0;
    if GetExitCodeProcess(parent.get(), &mut code) == 0 {
        return finish(dir, "parent", error());
    }
    if code != 0 {
        return finish(dir, "parent-exit", code);
    }
    if GetFileAttributesW(wide(dir.join("apply")).as_ptr()) == INVALID_FILE_ATTRIBUTES {
        return finish(dir, "handoff", ERROR_CANCELLED);
    }
    if let Some(original) = original {
        drop(parent);
        return replace_portable(dir, original, args);
    }
    let package = dir.join(if kind == "msi" {
        "package.msi"
    } else {
        "package.exe"
    });
    let Some(file) = create_file(
        &package,
        GENERIC_READ,
        FILE_SHARE_READ,
        OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN,
    ) else {
        return finish(dir, "verify", error());
    };
    let verified = verify(file.get(), &args[4]);
    let (code, launched) = if verified {
        install(&package, kind == "msi")
    } else {
        (0, false)
    };
    drop(file);
    if !verified {
        DeleteFileW(wide(&package).as_ptr());
        return finish(dir, "verify", ERROR_INVALID_DATA);
    }
    if launched {
        DeleteFileW(wide(&package).as_ptr());
    }
    if !launched {
        return finish(dir, "installer-start", code);
    }
    if code == ERROR_SUCCESS_REBOOT_REQUIRED || code == ERROR_SUCCESS_REBOOT_INITIATED {
        return finish(dir, "reboot-required", code);
    }
    if code != 0 {
        return finish(dir, "installer-exit", code);
    }
    let code = restart(args, 8);
    finish(dir, if code != 0 { "restart" } else { "complete" }, code)
}
fn main() {
    let args: Vec<OsString> = std::env::args_os().collect();
    if args.len() < 8 {
        std::process::exit(1);
    }
    unsafe {
        let mut exe = [0u16; 32768];
        let n = GetModuleFileNameW(null_mut(), exe.as_mut_ptr(), exe.len() as u32) as usize;
        if n == 0 || n >= exe.len() {
            std::process::exit(1);
        }
        let executable = PathBuf::from(OsString::from_wide(&exe[..n]));
        let Some(dir) = executable.parent() else {
            std::process::exit(1);
        };
        let result = CoInitializeEx(
            null(),
            COINIT_APARTMENTTHREADED as u32 | COINIT_DISABLE_OLE1DDE as u32,
        );
        if result < 0 {
            std::process::exit(finish(dir, "helper", result as u32));
        }
        let result = std::panic::catch_unwind(|| apply(dir, &args))
            .unwrap_or_else(|_| finish(dir, "helper", ERROR_GEN_FAILURE));
        CoUninitialize();
        std::process::exit(result);
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn number_validation_and_overflow() {
        assert_eq!(
            read_number(OsStr::new("18446744073709551615")),
            Some(u64::MAX)
        );
        for s in ["", "-1", "+1", " 1", "1x", "18446744073709551616"] {
            assert_eq!(read_number(OsStr::new(s)), None);
        }
    }
    #[test]
    fn quote_windows_arguments() {
        for (input, expected) in [
            ("", r#""""#),
            ("abc", r#""abc""#),
            ("a b", r#""a b""#),
            ("a\\", r#""a\\""#),
            ("a\"b", r#""a\"b""#),
        ] {
            assert_eq!(
                String::from_utf16(&quote(&raw(input))).ok(),
                Some(expected.to_string())
            );
        }
    }
    #[test]
    fn portable_staging_and_identifiers() {
        let dir = Path::new(r"C:\app\.sharpite-win-update-0123456789abcdef0123456789abcdef");
        let target = Path::new(r"C:\app\app.exe");
        assert!(portable_parts(
            dir,
            target,
            OsStr::new("example.app"),
            OsStr::new("1.2.3-beta+4")
        )
        .is_some());
        assert!(portable_parts(dir, target, OsStr::new("bad/id"), OsStr::new("1.0")).is_none());
        assert!(portable_parts(
            Path::new(r"C:\app\.sharpite-win-update-ABC"),
            target,
            OsStr::new("app"),
            OsStr::new("1")
        )
        .is_none());
    }
    #[test]
    fn verification_requires_the_exact_uppercase_sha256() {
        let path = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join(format!("sha256-probe-{}", std::process::id()));
        std::fs::write(&path, b"abc").expect("write isolated fixture");
        unsafe {
            let file = create_file(
                &path,
                GENERIC_READ,
                FILE_SHARE_READ,
                OPEN_EXISTING,
                FILE_FLAG_OPEN_REPARSE_POINT,
            )
            .expect("open fixture");
            assert!(verify(
                file.get(),
                OsStr::new("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD")
            ));
            drop(file);
            let file = create_file(
                &path,
                GENERIC_READ,
                FILE_SHARE_READ,
                OPEN_EXISTING,
                FILE_FLAG_OPEN_REPARSE_POINT,
            )
            .expect("reopen fixture");
            assert!(!verify(
                file.get(),
                OsStr::new("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")
            ));
        }
        std::fs::remove_file(path).expect("remove isolated fixture");
    }
}
