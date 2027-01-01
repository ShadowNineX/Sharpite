use crate::{abi::*, gtk::*};
use std::ffi::{c_char, c_void};
use std::ptr::null_mut;

mod about;
mod assets;
mod app_icon;
mod clipboard;
mod cursor_appearance;
mod downloads;
mod file_drag;
mod fullscreen_target;
mod launcher;
mod platform;
mod profile_cookies;
#[cfg(feature = "native-probes")]
mod probe;
#[cfg(feature = "native-probes")]
pub(super) unsafe fn run_probe() {
    probe::run()
}
mod services;
mod transient_hide;
mod website_data;
#[cfg(feature = "linux-fixtures")]
pub(super) mod tests;
mod window;
mod window_resize;
mod window_shape;
use platform::*;

#[repr(C)]
struct SharpiteWindow {
    id: i32,
    asset_requests: *mut GHashTable,
    title_bar_theme: i32,
    min_width: i32,
    min_height: i32,
    max_width: i32,
    max_height: i32,
    hint_width_inset: i32,
    hint_height_inset: i32,
    hint_scale: i32,
    content_limits: gboolean,
    window: *mut GtkWidget,
    box_: *mut GtkWidget,
    menu: *mut GtkWidget,
    context_menu: *mut GtkWidget,
    surface: *mut GtkWidget,
    pixels: *mut cairo_surface_t,
    input: *mut GtkIMContext,
    clicks: i32,
    click_x: i32,
    click_y: i32,
    click_button: guint,
    click_time: guint32,
    view: *mut WebKitWebView,
    ready: gboolean,
    load_failed: gboolean,
    privileged: gboolean,
    origin: *mut c_char,
}

static mut EVENTS: sp_event_fn = None;
static mut ASSETS: sp_asset_fn = None;
static mut UPLOADS: sp_upload_fn = None;
static mut REQUEST_BODY: Option<
    unsafe extern "C" fn(*mut WebKitURISchemeRequest) -> *mut GInputStream,
> = None;
static mut WINDOWS: *mut GHashTable = null_mut();
static mut APP_ICON: *mut GdkPixbuf = null_mut();
static mut TRAY: *mut GtkStatusIcon = null_mut();
static mut TRAY_MENU: *mut GtkWidget = null_mut();
static mut QUITTING: gboolean = 0;
static mut CHROMIUM: gboolean = 0;
static mut PORTAL_HOTKEYS_SELECTED: gboolean = 0;
static mut ASSET_REQUEST: sp_asset_request_fn = None;
static mut ASSET_MIDDLEWARE: gboolean = 0;
static mut RESOURCE_SCHEMES: *mut *mut c_char = null_mut();
static mut NEXT_ASSET_TICKET: i32 = 0;

unsafe fn lookup(id: i32) -> *mut SharpiteWindow {
    if WINDOWS.is_null() {
        return null_mut();
    }
    g_hash_table_lookup(WINDOWS, id as isize as *const c_void).cast()
}

unsafe fn emit(id: i32, kind: i32, value: *const c_char, status: *const c_char) -> i32 {
    EVENTS.map_or(0, |callback| callback(id, kind, value, status))
}

unsafe extern "C" fn wake_cb(_: gpointer) -> gboolean {
    emit(0, SP_WAKE, std::ptr::null(), std::ptr::null());
    0
}

#[no_mangle]
pub unsafe extern "C" fn sp_wake() {
    g_idle_add(Some(wake_cb), null_mut());
}
