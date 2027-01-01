//! AppKit desktop services and Carbon shortcuts.
mod about;
mod auth;
mod clipboard;
mod clipboard_image;
mod dialogs;
mod hotkeys;
mod menu;
mod opener;
#[cfg(feature = "native-probes")]
pub(super) use dialogs::{message_buttons_probe, message_severity_probe};
#[cfg(feature = "native-probes")]
pub(super) unsafe fn about_probe() {
    about::probe();
}
#[cfg(feature = "native-probes")]
pub(super) use menu::tray_activation_probe;

pub(super) unsafe fn stop_hotkeys() {
    hotkeys::stop_hotkeys();
}
pub(super) unsafe fn tray_button() -> *mut objc2::runtime::AnyObject {
    menu::tray_button()
}
pub(super) unsafe fn window_became_key(id: i32) {
    menu::window_became_key(id);
}
pub(super) unsafe fn window_closed(id: i32) {
    menu::window_closed(id);
}
pub(super) unsafe fn abort_dialog(id: i32) {
    dialogs::abort_dialog(id);
}
pub(super) unsafe fn shutdown() {
    dialogs::shutdown();
    stop_hotkeys();
    menu::shutdown();
}
