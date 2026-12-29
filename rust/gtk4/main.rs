#[cfg(target_os = "linux")]
#[path = "../src/abi.rs"]
mod abi;

#[cfg(target_os = "linux")]
#[path = "../src/webkit_asset_response.rs"]
mod webkit_asset_response;

#[cfg(target_os = "linux")]
#[allow(
    dead_code,
    improper_ctypes,
    non_camel_case_types,
    non_snake_case,
    non_upper_case_globals,
    unnecessary_transmutes
)]
mod gtk {
    include!(concat!(env!("OUT_DIR"), "/gtk4.rs"));
}

#[cfg(target_os = "linux")]
mod event_loop;

#[cfg(target_os = "linux")]
mod probe;

#[cfg(target_os = "linux")]
mod webview;

#[cfg(target_os = "linux")]
mod window;

#[cfg(target_os = "linux")]
fn main() -> std::process::ExitCode {
    probe::run()
}

#[cfg(not(target_os = "linux"))]
fn main() -> std::process::ExitCode {
    eprintln!("The GTK 4 probe requires Linux.");
    std::process::ExitCode::FAILURE
}
