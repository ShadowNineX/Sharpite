use crate::abi::*;
use objc2::runtime::AnyObject;
use std::cell::{Cell, RefCell};
use std::collections::HashMap;
use std::ffi::c_char;
use std::ptr::null_mut;
use std::rc::Rc;
use std::sync::atomic::{AtomicBool, AtomicPtr, Ordering};

mod activation_policy;
mod app;
mod app_icon;
mod appearance;
mod assets;
mod browser_downloads;
mod caption;
mod content_protection;
mod cursor;
mod cursor_appearance;
mod cursor_grab;
mod delegate;
mod dock;
mod download_policy;
mod first_mouse;
mod fullscreen_escape;
mod fullscreen_target;
mod inactive_scheduling;
mod input_enabled;
mod link_preview;
mod magnification;
mod minimum_font_size;
mod notch;
mod printing;
mod profile_cookies;
#[cfg(feature = "native-probes")]
mod probe;
mod services;
mod simple_fullscreen;
mod swipe_navigation;
mod tabbing;
mod title_bar;
mod transient_hide;
mod web_inspector;
mod webview;
mod webview_gestures;
mod window;
mod window_background;
mod window_order;
mod window_shadow;
#[cfg(feature = "native-probes")]
pub(super) unsafe fn run_probe() {
    probe::run()
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn run_scoped_probe(scope: &str) {
    probe::run_scoped(scope)
}

// Strong +1 Objective-C references from init, released on the UI thread after
// the last callback drops its Rc. Never borrow the map across an AppKit call.
struct WindowEntry {
    id: i32,
    window: *mut AnyObject,
    view: *mut AnyObject,
    delegate: *mut AnyObject,
    title_bar_theme: Cell<i32>,
    title_bar: title_bar::State,
    decorated: Cell<bool>,
    caption_buttons: Cell<[Option<bool>; 3]>,
    fullscreen_transition: Cell<bool>,
    prevent_fullscreen_escape: bool,
    fullscreen_pending: Cell<Option<bool>>,
    fullscreen_request: Cell<Option<u64>>,
    fullscreen_original_origin: Cell<Option<objc2_foundation::NSPoint>>,
    simple_fullscreen: simple_fullscreen::State,
    dismissal: transient_hide::Policy,
    focusable: Cell<bool>,
    input_blocker: input_enabled::InputBlocker,
    cursor_appearance: cursor_appearance::State,
    accepts_files: Cell<bool>,
    accept_first_mouse: bool,
    block_downloads: bool,
    browser_downloads: Option<browser_downloads::State>,
    backdrop: Cell<*mut AnyObject>,
    notch: bool,
}

impl Drop for WindowEntry {
    fn drop(&mut self) {
        unsafe {
            let _: () = objc2::msg_send![self.window, release];
            let _: () = objc2::msg_send![self.view, release];
            let _: () = objc2::msg_send![self.delegate, release];
        }
    }
}

// AppKit objects and their window registry are confined to the UI thread.
thread_local! {
    static WINDOWS: RefCell<HashMap<i32, Rc<WindowEntry>>> = RefCell::new(HashMap::new());
}
fn entry(id: i32) -> Option<Rc<WindowEntry>> {
    WINDOWS.with_borrow(|windows| windows.get(&id).cloned())
}
fn owner(object: *mut AnyObject) -> Option<Rc<WindowEntry>> {
    WINDOWS.with_borrow(|windows| {
        windows
            .values()
            .find(|e| e.window == object || e.view == object || e.delegate == object)
            .cloned()
    })
}
static EVENTS: AtomicPtr<()> = AtomicPtr::new(null_mut());
static QUITTING: AtomicBool = AtomicBool::new(false);

pub(super) unsafe fn emit(id: i32, kind: i32, value: *const c_char, source: *const c_char) -> i32 {
    let callback = EVENTS.load(Ordering::Acquire);
    if callback.is_null() {
        0
    } else {
        let callback: unsafe extern "C" fn(i32, i32, *const c_char, *const c_char) -> i32 =
            std::mem::transmute(callback);
        callback(id, kind, value, source)
    }
}

pub(super) unsafe fn get_window(id: i32) -> *mut AnyObject {
    WINDOWS.with(|windows| {
        windows
            .borrow()
            .get(&id)
            .map_or(null_mut(), |entry| entry.window)
    })
}

unsafe fn get_view(id: i32) -> *mut AnyObject {
    WINDOWS.with(|windows| {
        windows
            .borrow()
            .get(&id)
            .map_or(null_mut(), |entry| entry.view)
    })
}

pub(super) unsafe fn is_quitting() -> bool {
    QUITTING.load(Ordering::Acquire)
}

pub(super) unsafe fn is_initialized() -> bool {
    !EVENTS.load(Ordering::Acquire).is_null()
}
