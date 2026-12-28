mod abi;
mod file;
#[cfg(any(target_os = "linux", target_os = "macos", test))]
mod file_dialog_filters;
mod notifications;
mod profile_cookies;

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

// Old ABI 19 adapters keep working for existing apps. Opt-in policies
// require an explicit support check before the first navigation.
#[no_mangle]
pub extern "C" fn sp_webview_permission_version() -> i32 {
    1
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

#[cfg(all(target_os = "macos", feature = "native-probes"))]
pub fn run_macos_probe(scope: &str) {
    unsafe { macos::run_scoped_probe(scope) }
}
