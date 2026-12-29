//! Independent Windows SDK shell notification registration probe.
use std::{
    ffi::c_void,
    mem::{size_of, zeroed},
    ptr::{addr_of_mut, null, null_mut},
    thread::sleep,
    time::{Duration, Instant},
};
use windows_sys::{
    core::BOOL,
    w,
    Win32::{
        Foundation::*,
        System::LibraryLoader::GetModuleHandleW,
        UI::{Shell::*, WindowsAndMessaging::*},
    },
};

fn main() {
    let diagnose = std::env::args().skip(1).any(|arg| arg == "--diagnose");
    std::process::exit(unsafe { run(diagnose) });
}

#[link(name = "kernel32")]
extern "system" {
    fn ProcessIdToSessionId(process_id: u32, session_id: *mut u32) -> BOOL;
}

#[link(name = "user32")]
extern "system" {
    fn OpenInputDesktop(flags: u32, inherit: BOOL, access: u32) -> *mut c_void;
    fn CloseDesktop(desktop: *mut c_void) -> BOOL;
}

unsafe fn diagnose_shell() {
    let start = Instant::now();
    let (shell, taskbar) = loop {
        let shell = GetShellWindow();
        let taskbar = FindWindowW(w!("Shell_TrayWnd"), null());
        if (!shell.is_null() && !taskbar.is_null()) || start.elapsed() >= Duration::from_secs(3) {
            break (shell, taskbar);
        }
        sleep(Duration::from_millis(100));
    };

    let mut shell_process = 0;
    let mut taskbar_process = 0;
    if !shell.is_null() {
        GetWindowThreadProcessId(shell, &mut shell_process);
    }
    if !taskbar.is_null() {
        GetWindowThreadProcessId(taskbar, &mut taskbar_process);
    }
    let mut current_session = 0;
    let mut shell_session = 0;
    let same_session = shell_process != 0
        && ProcessIdToSessionId(std::process::id(), &mut current_session) != 0
        && ProcessIdToSessionId(shell_process, &mut shell_session) != 0
        && current_session == shell_session;
    let input = OpenInputDesktop(0, 0, 0x0001); // DESKTOP_READOBJECTS
    let input_available = !input.is_null();
    if input_available {
        CloseDesktop(input);
    }
    println!(
        "Native shell context: shell={}, taskbar={}, common process={}, same session={}, input desktop readable={}",
        !shell.is_null(),
        !taskbar.is_null(),
        shell_process != 0 && shell_process == taskbar_process,
        same_session,
        input_available,
    );
}

unsafe fn run(diagnose: bool) -> i32 {
    if diagnose {
        diagnose_shell();
    }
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
    if added && diagnose {
        let id = NOTIFYICONIDENTIFIER {
            cbSize: size_of::<NOTIFYICONIDENTIFIER>() as u32,
            hWnd: owner,
            uID: 1,
            guidItem: zeroed(),
        };
        let mut bounds: RECT = zeroed();
        let status = Shell_NotifyIconGetRect(&id, &mut bounds);
        println!(
            "Native shell rectangle: HRESULT=0x{:08x}, nonempty={}",
            status as u32,
            status == 0 && bounds.right > bounds.left && bounds.bottom > bounds.top,
        );
    }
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
