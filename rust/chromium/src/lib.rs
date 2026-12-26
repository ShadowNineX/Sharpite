//! Sandboxed Chromium helper for Windows and Linux.
mod assets;
mod browser;
mod client;
mod policy;
mod renderer;
mod wayland;
mod wire;

use cef::*;

// CEF's signed bootstrap creates the sandbox for both browser and children.
// Never initialize it with a missing sandbox context.
#[cfg(windows)]
#[no_mangle]
pub unsafe extern "C" fn RunWinMain(
    instance: *mut u8,
    _: *mut u16,
    _: i32,
    sandbox: *mut u8,
    _: *mut u8,
) -> i32 {
    use windows_sys::Win32::{
        Foundation::{SetHandleInformation, HANDLE_FLAG_INHERIT},
        Storage::FileSystem::{GetFileType, FILE_TYPE_PIPE},
        System::Console::{GetStdHandle, STD_INPUT_HANDLE, STD_OUTPUT_HANDLE},
    };
    if sandbox.is_null() || instance.is_null() {
        return 1;
    }
    for kind in [STD_INPUT_HANDLE, STD_OUTPUT_HANDLE] {
        let handle = GetStdHandle(kind);
        if GetFileType(handle) == FILE_TYPE_PIPE
            && SetHandleInformation(handle, HANDLE_FLAG_INHERIT, 0) == 0
        {
            return 1;
        }
    }
    run(
        &MainArgs {
            instance: sys::HINSTANCE(instance.cast()),
        },
        sandbox,
    )
}

#[cfg(target_os = "linux")]
pub fn main_linux() -> i32 {
    for fd in [libc::STDIN_FILENO, libc::STDOUT_FILENO] {
        if unsafe { libc::fcntl(fd, libc::F_SETFD, libc::FD_CLOEXEC) } == -1
            && std::io::Error::last_os_error().raw_os_error() != Some(libc::EBADF)
        {
            return 1;
        }
    }
    let args = args::Args::new();
    run(args.as_main_args(), std::ptr::null_mut())
}

// cef_api_hash selects the process-wide ABI on the first call. The generated
// bindings include trailing fields absent from a CEF_API_VERSION=15600 build.
const _: () = {
    assert!(sys::CEF_API_VERSION == 999999);
    assert!(sys::CEF_VERSION_MAJOR == 156);
    assert!(sys::CEF_VERSION_MINOR == 0);
    assert!(sys::CEF_VERSION_PATCH == 31);
};

fn matching_runtime() -> bool {
    for (entry, expected) in [(0, env!("CEF_API_HASH")), (2, env!("CEF_COMMIT"))] {
        // Call the library directly so --as-needed retains it in the Linux
        // test executable even when no other CEF symbols are referenced.
        let value = unsafe { sys::cef_api_hash(sys::CEF_API_VERSION, entry) };
        if value.is_null()
            || unsafe { std::ffi::CStr::from_ptr(value) }.to_bytes() != expected.as_bytes()
        {
            return false;
        }
    }
    unsafe { sys::cef_api_version() == sys::CEF_API_VERSION }
}

#[test]
fn loaded_cef_matches_generated_bindings() {
    assert!(matching_runtime());
}

fn run(args: &MainArgs, sandbox: *mut u8) -> i32 {
    if !matching_runtime() {
        return 1;
    }
    let mut app = renderer::app();
    let code = execute_process(Some(args), Some(&mut app), sandbox);
    if code >= 0 {
        return code;
    }
    #[cfg(target_os = "linux")]
    unsafe {
        libc::signal(libc::SIGPIPE, libc::SIG_IGN);
    }
    let Ok(exe) = std::env::current_exe() else {
        return 1;
    };
    let Some(directory) = exe.parent().and_then(|d| d.to_str()) else {
        return 1;
    };
    let Ok(root) = std::env::var("SHARPITE_CEF_CACHE") else {
        return 1;
    };
    if !std::path::Path::new(&root).is_absolute() {
        return 1;
    }
    let settings = Settings {
        command_line_args_disabled: 1,
        windowless_rendering_enabled: wayland::enabled() as i32,
        log_severity: LogSeverity::WARNING,
        resources_dir_path: CefString::from(directory),
        locales_dir_path: CefString::from(format!("{directory}/locales").as_str()),
        root_cache_path: CefString::from(root.as_str()),
        log_file: CefString::from(format!("{root}/browser.log").as_str()),
        ..Default::default()
    };
    if initialize(Some(args), Some(&settings), Some(&mut app), sandbox) == 0 {
        let code = get_exit_code();
        let reason = if code == sys::cef_resultcode_t::CEF_RESULT_CODE_PROFILE_IN_USE as i32
            || code == sys::cef_resultcode_t::CEF_RESULT_CODE_NORMAL_EXIT_PROCESS_NOTIFIED as i32
        {
            "Chromium is already running for this app ID. Use single-instance activation or a distinct app ID."
        } else {
            "Chromium initialization failed. Check browser.log in the app's Chromium directory."
        };
        wire::signal(wire::FATAL, 0, reason);
        return code;
    }
    let _output = wire::Output::start(wayland::enabled());
    let reader = std::thread::spawn(browser::receive);
    run_message_loop();
    let _ = reader.join();
    if browser::finish() {
        wire::signal(wire::FINALIZING, 0, "");
    }
    shutdown();
    0
}
