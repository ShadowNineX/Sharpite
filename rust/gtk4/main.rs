#[cfg(target_os = "linux")]
#[path = "../src/abi.rs"]
mod abi;

#[cfg(target_os = "linux")]
#[path = "../src/webkit_asset_response.rs"]
mod webkit_asset_response;

#[cfg(target_os = "linux")]
mod gtk;

#[cfg(target_os = "linux")]
mod event_loop;

#[cfg(target_os = "linux")]
mod probe;

#[cfg(target_os = "linux")]
#[allow(dead_code)] // The lifecycle library also uses webview controls.
mod webview;

#[cfg(target_os = "linux")]
#[allow(dead_code)] // The lifecycle library also uses window controls.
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
