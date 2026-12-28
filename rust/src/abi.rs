//! ABI shared by the desktop adapters. Calls run on the UI thread except for
//! explicitly thread-safe wake, stream and authentication operations. Strings
//! are borrowed NUL-terminated UTF-8 unless an explicit length is supplied.
#![allow(non_camel_case_types, dead_code)]
use std::ffi::{c_char, c_void};

pub const SP_ABI_VERSION: i32 = 19;

#[cfg(test)]
mod tests {
    use super::*;
    use std::mem::{offset_of, size_of};

    #[test]
    fn layouts_match_the_managed_adapter() {
        assert_eq!(size_of::<sp_placement_rect>(), 16);
        assert_eq!(size_of::<sp_placement_info>(), 48);
        assert_eq!(size_of::<sp_window_info>(), 56);
        assert_eq!(size_of::<sp_display_info>(), 44);
        assert_eq!(offset_of!(sp_asset_stream, length), 8);
        assert_eq!(offset_of!(sp_asset_stream, read), 16);
        assert_eq!(
            size_of::<sp_asset_stream>(),
            if cfg!(target_pointer_width = "32") {
                32
            } else {
                40
            }
        );
    }

    #[test]
    fn image_size_guards_precede_multiplication() {
        assert_eq!(sp_clipboard_image_size(0, 1), 0);
        assert_eq!(sp_clipboard_image_size(i32::MAX, i32::MAX), 0);
        assert_eq!(
            sp_clipboard_image_size(1, SP_CLIPBOARD_IMAGE_LIMIT / 4),
            SP_CLIPBOARD_IMAGE_LIMIT
        );
        assert_eq!(sp_clipboard_image_size(4096, 4096), 0);
    }
}
pub const SP_ASSET_REQUEST_BODY_LIMIT: i32 = 16 * 1024 * 1024;
pub const SP_ASSET_HEADER_LIMIT: i32 = 32 * 1024;
pub const SP_CLIPBOARD_IMAGE_LIMIT: i32 = 64 * 1024 * 1024 - 8;

pub fn sp_clipboard_image_size(width: i32, height: i32) -> i32 {
    if width <= 0 || height <= 0 || width > SP_CLIPBOARD_IMAGE_LIMIT / 4 / height {
        return 0;
    }
    width * height * 4
}

pub type sp_event_fn = Option<unsafe extern "C" fn(i32, i32, *const c_char, *const c_char) -> i32>;
pub type sp_reply_fn =
    Option<unsafe extern "C" fn(*mut c_void, i32, *const c_char, *const c_void, i32)>;
pub type sp_asset_reply_fn = Option<
    unsafe extern "C" fn(
        *mut c_void,
        i32,
        *const c_char,
        *const c_char,
        *const c_void,
        i32,
        *const sp_asset_stream,
    ),
>;
pub type sp_asset_fn = Option<
    unsafe extern "C" fn(
        i32,
        *const c_char,
        *const c_char,
        *const c_char,
        *const c_char,
        *mut c_void,
        sp_asset_reply_fn,
    ),
>;
pub type sp_read_body_fn = Option<unsafe extern "C" fn(*mut c_void, *mut c_void, i32) -> i32>;
pub type sp_upload_fn =
    Option<unsafe extern "C" fn(i32, *const c_char, *mut c_void, sp_read_body_fn) -> i32>;
pub type sp_asset_request_fn = Option<
    unsafe extern "C" fn(i32, i32, *const c_char, *const c_char, *const c_char, *const c_void, i32),
>;
pub type sp_asset_cancel_fn = Option<unsafe extern "C" fn(i32, i32)>;
pub type sp_display_fn =
    Option<unsafe extern "C" fn(*mut c_void, *const c_char, *const sp_display_info)>;
pub type sp_clipboard_image_reply_fn =
    Option<unsafe extern "C" fn(*mut c_void, i32, i32, i32, *const u8, i32)>;

// The receiver copies a stream, takes ownership of its context, and closes it
// once after outstanding reads. Cancellation may run during a read.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct sp_asset_stream {
    pub ctx: *mut c_void,
    pub length: i64,
    pub read: Option<unsafe extern "C" fn(*mut c_void, i64, *mut c_void, i32) -> i32>,
    pub close: Option<unsafe extern "C" fn(*mut c_void)>,
    pub cancel: Option<unsafe extern "C" fn(*mut c_void)>,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct sp_placement_rect {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct sp_placement_info {
    pub work: sp_placement_rect,
    pub icon: sp_placement_rect,
    pub width: i32,
    pub height: i32,
    pub offset_x: i32,
    pub offset_y: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct sp_window_info {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
    pub visible: i32,
    pub focused: i32,
    pub minimized: i32,
    pub maximized: i32,
    pub fullscreen: i32,
    pub topmost: i32,
    pub resizable: i32,
    pub zoom: i32,
    pub can_back: i32,
    pub can_forward: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct sp_display_info {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
    pub work_x: i32,
    pub work_y: i32,
    pub work_width: i32,
    pub work_height: i32,
    pub scale_percent: i32,
    pub primary: i32,
    pub current: i32,
}

// sp_event_kind
pub const SP_WAKE: i32 = 1;
pub const SP_NAVIGATING: i32 = 2;
pub const SP_READY: i32 = 3;
pub const SP_MESSAGE: i32 = 4;
pub const SP_CLOSING: i32 = 5;
pub const SP_CLOSED: i32 = 6;
pub const SP_MENU: i32 = 7;
pub const SP_ERROR: i32 = 8;
pub const SP_TRAY_LOST: i32 = 9;
pub const SP_TRAY_READY: i32 = 10;
pub const SP_COMMITTED: i32 = 11;
pub const SP_LOAD_FAILED: i32 = 12;
pub const SP_PROVISIONAL_FAILED: i32 = 13;
pub const SP_MAXIMIZE_HOVER: i32 = 14;
pub const SP_WINDOW_CHANGED: i32 = 15;
pub const SP_THEME_CHANGED: i32 = 16;
pub const SP_FILE_DROP: i32 = 17;
pub const SP_HOTKEY: i32 = 18;
pub const SP_PROCESS_LOST: i32 = 19;
pub const SP_CONTEXT: i32 = 20;
pub const SP_OPEN_URL: i32 = 21;
pub const SP_APP_ACTION: i32 = 22;
pub const SP_TASKBAR_READY: i32 = 23;
pub const SP_CHROMIUM_INPUT: i32 = 24;
pub const SP_HOTKEY_RELEASED: i32 = 25;
pub const SP_HOTKEY_PORTAL_BOUND: i32 = 26;
pub const SP_HOTKEY_PORTAL_CLOSED: i32 = 27;
pub const SP_PERMISSION: i32 = 28;
pub const SP_TRAY_ACTIVATED: i32 = 29;
pub const SP_DOCUMENT_TITLE_CHANGED: i32 = 30;
#[cfg(any(target_os = "linux", target_os = "macos"))]
pub const SP_FILE_DRAG_CHANGED: i32 = 55;

// sp_extra_kind
pub const SP_DROPS: i32 = 1;
pub const SP_PROGRESS: i32 = 2;
pub const SP_BADGE: i32 = 3;
pub const SP_FLASH: i32 = 4;
pub const SP_BACKDROP: i32 = 5;
pub const SP_DEVTOOLS: i32 = 6;
pub const SP_CLEAR_DATA: i32 = 7;
pub const SP_TITLE_BAR_THEME: i32 = 8;
pub const SP_PROGRESS_PAUSED: i32 = 9;
pub const SP_PROGRESS_ERROR: i32 = 10;
pub const SP_APP_ACTIONS: i32 = 11;
pub const SP_OWNER: i32 = 12;
pub const SP_IGNORE_CURSOR_EVENTS: i32 = 13;
pub const SP_FOCUSABLE: i32 = 14;
pub const SP_VISIBLE_ON_ALL_WORKSPACES: i32 = 15;
pub const SP_TASKBAR_VISIBILITY: i32 = 16;

// sp_title_bar_theme
pub const SP_THEME_SYSTEM: i32 = 0;
pub const SP_THEME_LIGHT: i32 = 1;
pub const SP_THEME_DARK: i32 = 2;

// sp_window_command
pub const SP_DRAG: i32 = 1;
pub const SP_MINIMIZE: i32 = 2;
pub const SP_MAXIMIZE: i32 = 3;
pub const SP_RESTORE: i32 = 4;
pub const SP_TOGGLE_MAXIMIZE: i32 = 5;

// sp_control_kind
pub const SP_TITLE: i32 = 1;
pub const SP_SIZE: i32 = 2;
pub const SP_POSITION: i32 = 3;
pub const SP_CENTER: i32 = 4;
pub const SP_FOCUS: i32 = 5;
pub const SP_TOPMOST: i32 = 6;
pub const SP_RESIZABLE: i32 = 7;
pub const SP_FULLSCREEN: i32 = 8;
pub const SP_MIN_SIZE: i32 = 9;
pub const SP_MAX_SIZE: i32 = 10;
pub const SP_ZOOM: i32 = 11;
pub const SP_BACK: i32 = 12;
pub const SP_FORWARD: i32 = 13;
pub const SP_PRINT: i32 = 14;
pub const SP_DECORATIONS: i32 = 15;
pub const SP_DECORATIONS_QUERY: i32 = 16;
pub const SP_NAVIGATE: i32 = 17;

// sp_dialog_kind
pub const SP_OPEN_FILES: i32 = 1;
pub const SP_OPEN_FOLDER: i32 = 2;
pub const SP_SAVE_FILE: i32 = 3;
pub const SP_CONFIRM: i32 = 4;
pub const SP_OPEN_FILE: i32 = 5;
pub const SP_OPEN_FOLDERS: i32 = 6;

// sp_tray_status
pub const SP_TRAY_UNAVAILABLE: i32 = 0;
pub const SP_TRAY_ACTIVE: i32 = 1;
pub const SP_TRAY_PENDING: i32 = 2;

// sp_notification_result
pub const SP_NOTIFICATION_UNAVAILABLE: i32 = 0;
pub const SP_NOTIFICATION_SUBMITTED: i32 = 1;
pub const SP_NOTIFICATION_QUIET: i32 = 2;
