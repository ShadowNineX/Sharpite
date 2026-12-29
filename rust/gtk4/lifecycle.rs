//! Private GTK4 lifecycle ABI seam. This library is only for qualification.

#[cfg(target_os = "linux")]
#[path = "../src/abi.rs"]
mod abi;

#[cfg(target_os = "linux")]
mod event_loop;
#[cfg(target_os = "linux")]
mod gtk;
#[cfg(target_os = "linux")]
mod host;
#[cfg(target_os = "linux")]
#[allow(dead_code)]
mod webview;
#[cfg(target_os = "linux")]
mod window;
