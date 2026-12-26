use super::*;

mod browser_client;
mod file_manager;
mod notifications;
mod permissions;
mod portal_hotkeys;
mod portal_hotkeys_service;
mod title_bar;
mod x11_hotkeys;

pub unsafe fn run_fixture(kind: &str, args: Vec<String>) -> i32 {
    match kind {
        "x11-hotkeys" => x11_hotkeys::run(&args),
        "portal-hotkeys" => portal_hotkeys::run(&args),
        "portal-hotkeys-service" => portal_hotkeys_service::run(&args),
        "browser-client" => browser_client::run(&args),
        "title-bar-x11" => title_bar::run(args),
        "file-manager" => file_manager::run(args),
        "notification-service" => notifications::run(),
        "permission-probe" => permissions::run(),
        _ => {
            eprintln!("Unknown native fixture: {kind}");
            1
        }
    }
}
