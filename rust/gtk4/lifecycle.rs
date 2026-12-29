//! Private GTK4 lifecycle ABI seam. This library is only for qualification.

#[cfg(target_os = "linux")]
#[path = "../src/abi.rs"]
mod abi;
#[cfg(target_os = "linux")]
mod app_icon;
#[cfg(target_os = "linux")]
mod assets;
#[cfg(target_os = "linux")]
mod clipboard;
#[cfg(target_os = "linux")]
mod clipboard_image;
#[cfg(target_os = "linux")]
mod cursor_appearance;

#[cfg(target_os = "linux")]
mod event_loop;
#[cfg(target_os = "linux")]
mod file_dialog;
#[cfg(target_os = "linux")]
#[path = "../src/file_dialog_filters.rs"]
mod file_dialog_filters;
#[cfg(target_os = "linux")]
mod gtk;
#[cfg(target_os = "linux")]
mod host;
#[cfg(target_os = "linux")]
mod ipc;
#[cfg(all(target_os = "linux", feature = "managed-fixture"))]
mod managed_fixture;
#[cfg(target_os = "linux")]
mod message_dialog;
#[cfg(target_os = "linux")]
mod permission;
#[cfg(target_os = "linux")]
#[path = "../src/webkit_asset_response.rs"]
mod webkit_asset_response;
#[cfg(target_os = "linux")]
#[allow(dead_code)]
mod webview;
#[cfg(target_os = "linux")]
mod window;
