//! Load the real x86 native and MSI DLLs and exercise their exported ABI.
#[cfg(target_arch = "x86")]
#[path = "../../../../src/abi.rs"]
mod abi;

#[cfg(not(target_arch = "x86"))]
fn main() {
    eprintln!("This ABI probe must be built and run as x86.");
    std::process::exit(2);
}

#[cfg(target_arch = "x86")]
mod x86 {
    use super::abi::*;
    use std::{
        ffi::{c_char, c_void, OsStr},
        mem::{offset_of, size_of, transmute},
        os::windows::ffi::OsStrExt,
        ptr,
        sync::atomic::{AtomicI32, Ordering},
    };
    use windows_sys::Win32::{
        Foundation::*,
        System::LibraryLoader::*,
        UI::Shell::{NOTIFYICONDATAW, NOTIFYICONIDENTIFIER},
    };

    const _: () = {
        assert!(size_of::<*const ()>() == 4);
        assert!(size_of::<NOTIFYICONDATAW>() == 956);
        assert!(size_of::<NOTIFYICONIDENTIFIER>() == 28);
        assert!(offset_of!(sp_asset_stream, ctx) == 0);
        assert!(offset_of!(sp_asset_stream, length) == 8);
        assert!(offset_of!(sp_asset_stream, read) == 16);
        assert!(offset_of!(sp_asset_stream, close) == 20);
        assert!(offset_of!(sp_asset_stream, cancel) == 24);
        assert!(size_of::<sp_asset_stream>() == 32);
    };
    static CLOSED: AtomicI32 = AtomicI32::new(0);
    unsafe extern "C" fn close_stream(ctx: *mut c_void) {
        if ctx == (&CLOSED as *const AtomicI32).cast_mut().cast() {
            CLOSED.fetch_add(1, Ordering::Relaxed);
        }
    }
    unsafe extern "C" fn event(_: i32, _: i32, _: *const c_char, _: *const c_char) -> i32 {
        0
    }
    unsafe extern "C" fn asset(
        _: i32,
        _: *const c_char,
        _: *const c_char,
        _: *const c_char,
        _: *const c_char,
        _: *mut c_void,
        _: sp_asset_reply_fn,
    ) {
    }
    unsafe extern "C" fn upload(
        _: i32,
        _: *const c_char,
        _: *mut c_void,
        _: sp_read_body_fn,
    ) -> i32 {
        0
    }
    fn wide(s: &OsStr) -> Vec<u16> {
        s.encode_wide().chain([0]).collect()
    }
    struct Library(HMODULE);
    impl Drop for Library {
        fn drop(&mut self) {
            unsafe {
                FreeLibrary(self.0);
            }
        }
    }
    type Version = unsafe extern "C" fn() -> i32;
    type Init = unsafe extern "C" fn(sp_event_fn, sp_asset_fn, sp_upload_fn) -> i32;
    type Complete = unsafe extern "C" fn(
        i32,
        i32,
        i32,
        *const c_char,
        *const c_char,
        *const c_void,
        i32,
        *const sp_asset_stream,
    );
    pub unsafe fn run() -> i32 {
        let args: Vec<_> = std::env::args_os().collect();
        if args.len() != 3 {
            return 2;
        }
        let native = LoadLibraryW(wide(&args[1]).as_ptr());
        let msi = LoadLibraryW(wide(&args[2]).as_ptr());
        if native.is_null() || msi.is_null() {
            if !native.is_null() {
                FreeLibrary(native);
            }
            if !msi.is_null() {
                FreeLibrary(msi);
            }
            return 3;
        }
        let native = Library(native);
        let msi = Library(msi);
        let version = GetProcAddress(native.0, c"sp_abi_version".as_ptr().cast());
        let init = GetProcAddress(native.0, c"sp_init".as_ptr().cast());
        let complete = GetProcAddress(native.0, c"sp_asset_complete".as_ptr().cast());
        let (Some(version), Some(init), Some(complete)) = (version, init, complete) else {
            return 4;
        };
        let version: Version = transmute(version);
        let init: Init = transmute(init);
        let complete: Complete = transmute(complete);
        if version() != SP_ABI_VERSION
            || GetProcAddress(msi.0, c"CheckWebView2Minimum".as_ptr().cast()).is_none()
            || GetProcAddress(msi.0, c"VerifyWebView2Minimum".as_ptr().cast()).is_none()
        {
            return 4;
        }
        if init(Some(event), Some(asset), Some(upload)) == 0 {
            return 5;
        }
        CLOSED.store(0, Ordering::Relaxed);
        let stream = sp_asset_stream {
            ctx: (&CLOSED as *const AtomicI32).cast_mut().cast(),
            length: 0,
            read: None,
            close: Some(close_stream),
            cancel: None,
        };
        for _ in 0..1000 {
            complete(
                123,
                123,
                200,
                c"".as_ptr(),
                c"".as_ptr(),
                ptr::null(),
                0,
                &stream,
            );
        }
        if CLOSED.load(Ordering::Relaxed) != 1000 {
            return 6;
        }
        drop(msi);
        drop(native);
        println!("PASS: x86 native exports, stream layout and cdecl callbacks");
        0
    }
}
#[cfg(target_arch = "x86")]
fn main() {
    std::process::exit(unsafe { x86::run() });
}
