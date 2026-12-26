//! Independent Windows SDK shell notification registration probe.
use std::{
    mem::{size_of, zeroed},
    ptr::{addr_of_mut, null, null_mut},
};
use windows_sys::{
    w,
    Win32::{
        Foundation::*,
        System::LibraryLoader::GetModuleHandleW,
        UI::{Shell::*, WindowsAndMessaging::*},
    },
};

fn main() {
    std::process::exit(unsafe { run() });
}
unsafe fn run() -> i32 {
    let owner = CreateWindowExW(
        0,
        w!("STATIC"),
        w!(""),
        0,
        0,
        0,
        0,
        0,
        null_mut(),
        null_mut(),
        GetModuleHandleW(null()),
        null(),
    );
    if owner.is_null() {
        return 3;
    }
    let icon = LoadIconW(null_mut(), 32512usize as *const u16);
    if icon.is_null() {
        DestroyWindow(owner);
        return 3;
    }
    let mut data: NOTIFYICONDATAW = zeroed();
    data.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
    data.hWnd = owner;
    data.uID = 1;
    data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    data.uCallbackMessage = WM_APP + 2;
    data.hIcon = icon;
    let tip: Vec<u16> = "Sharpite shell availability test"
        .encode_utf16()
        .chain([0])
        .collect();
    // The Windows x86 SDK struct is packed, so do not create a reference to szTip.
    std::ptr::copy_nonoverlapping(
        tip.as_ptr(),
        addr_of_mut!(data.szTip).cast::<u16>(),
        tip.len(),
    );
    SetLastError(ERROR_SUCCESS);
    let added = Shell_NotifyIconW(NIM_ADD, &data) != 0;
    let error = GetLastError();
    let removed = !added || Shell_NotifyIconW(NIM_DELETE, &data) != 0;
    let destroyed = DestroyWindow(owner) != 0;
    println!(
        "Native shell registration: {} ({}), NOTIFYICONDATAW size: {}",
        if added { "accepted" } else { "refused" },
        error,
        size_of::<NOTIFYICONDATAW>()
    );
    if !removed || !destroyed {
        3
    } else if added {
        0
    } else {
        2
    }
}
