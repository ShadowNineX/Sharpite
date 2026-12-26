mod abi;
mod file;
mod notifications;

#[cfg(windows)]
mod win32;

#[cfg(target_os = "macos")]
mod macos;

#[cfg(target_os = "linux")]
mod linux;

#[cfg(all(target_os = "linux", feature = "linux-fixtures"))]
pub fn run_linux_fixture(kind: &str, args: Vec<String>) -> i32 {
    unsafe { linux::tests::run_fixture(kind, args) }
}

#[cfg(target_os = "linux")]
#[allow(
    non_camel_case_types,
    non_snake_case,
    non_upper_case_globals,
    dead_code,
    improper_ctypes,
    unnecessary_transmutes
)]
mod gtk {
    include!(concat!(env!("OUT_DIR"), "/gtk.rs"));
}

#[no_mangle]
pub extern "C" fn sp_abi_version() -> i32 {
    abi::SP_ABI_VERSION
}

#[cfg(feature = "native-probes")]
pub fn run_native_probe() {
    #[cfg(target_os = "linux")]
    unsafe {
        linux::run_probe()
    }
    #[cfg(target_os = "macos")]
    unsafe {
        macos::run_probe()
    }
}
