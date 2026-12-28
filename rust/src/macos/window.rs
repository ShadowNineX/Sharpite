//! Window inspection and display geometry, in AppKit desktop points.
use super::{
    app, caption, cursor_grab, emit, entry, fullscreen_target, is_quitting, services,
    simple_fullscreen, title_bar, window_order,
};
use crate::abi::*;
use block2::RcBlock;
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
};
use objc2_app_kit::NSWindowCollectionBehavior;
use objc2_foundation::{NSOperatingSystemVersion, NSPoint, NSRect, NSSize, NSString};
use std::ffi::{c_char, c_void, CStr};
use std::ptr;

#[link(name = "AppKit", kind = "framework")]
extern "C" {
    static NSPasteboardTypeFileURL: *mut AnyObject;
}
#[link(name = "WebKit", kind = "framework")]
extern "C" {
    static WKWebsiteDataTypeMemoryCache: *mut AnyObject;
    static WKWebsiteDataTypeDiskCache: *mut AnyObject;
    static WKWebsiteDataTypeCookies: *mut AnyObject;
}

const TITLED: usize = 1;
const CLOSABLE: usize = 1 << 1;
const RESIZABLE: usize = 1 << 3;
const FULLSCREEN: usize = 1 << 14;

unsafe fn native_string(text: *const c_char) -> objc2::rc::Retained<NSString> {
    if text.is_null() {
        NSString::from_str("")
    } else {
        NSString::from_str(CStr::from_ptr(text).to_str().unwrap_or(""))
    }
}

pub(super) unsafe fn set_title_bar_theme(window: *mut AnyObject, theme: i32) -> i32 {
    if window.is_null() || !(SP_THEME_SYSTEM..=SP_THEME_DARK).contains(&theme) {
        return 0;
    }
    let style: usize = msg_send![window, styleMask];
    if style & TITLED == 0 {
        return 0;
    }
    let process: *mut AnyObject = msg_send![class!(NSProcessInfo), processInfo];
    let supported: Bool = msg_send![process, isOperatingSystemAtLeastVersion: NSOperatingSystemVersion {
        majorVersion: 10, minorVersion: 14, patchVersion: 0
    }];
    if !supported.as_bool() {
        return 0;
    }
    let appearance: *mut AnyObject = if theme == SP_THEME_SYSTEM {
        ptr::null_mut()
    } else {
        let name = NSString::from_str(if theme == SP_THEME_DARK {
            "NSAppearanceNameDarkAqua"
        } else {
            "NSAppearanceNameAqua"
        });
        msg_send![class!(NSAppearance), appearanceNamed: &*name]
    };
    let _: () = msg_send![window, setAppearance: appearance];
    1
}

pub(super) unsafe fn apply_decorations(id: i32) {
    let Some(w) = entry(id) else {
        return;
    };
    let window = w.window;
    let style: usize = msg_send![window, styleMask];
    if w.fullscreen_transition.get() || w.simple_fullscreen.active() || style & FULLSCREEN != 0 {
        return;
    }
    let next = if w.decorated.get() {
        style | TITLED | CLOSABLE
    } else {
        style & !(TITLED | CLOSABLE)
    };
    let next = caption::with_preferences(&w, next);
    let next = title_bar::style_mask(next, w.title_bar.policy(), w.decorated.get());
    if style == next {
        let toolbar = title_bar::detach_unused_toolbar(&w);
        title_bar::apply_properties(&w);
        title_bar::restore_toolbar_chrome(&w, toolbar);
        caption::apply_zoom(&w);
        return;
    }
    let zoomed: Bool = msg_send![window, isZoomed];
    let minimized: Bool = msg_send![window, isMiniaturized];
    let old: NSRect = msg_send![window, frame];
    let content: NSRect = msg_send![window, contentRectForFrameRect: old];
    let toolbar = title_bar::detach_unused_toolbar(&w);
    let _: () = msg_send![window, setStyleMask: next];
    title_bar::apply_properties(&w);
    title_bar::restore_toolbar_chrome(&w, toolbar);
    if !zoomed.as_bool() && !minimized.as_bool() {
        let mut frame: NSRect = msg_send![window, frameRectForContentRect: content];
        frame.origin.x = old.origin.x;
        frame.origin.y = old.origin.y + old.size.height - frame.size.height;
        let visible: Bool = msg_send![window, isVisible];
        let _: () = msg_send![window, setFrame: frame, display: visible];
    }
    if w.decorated.get() {
        set_title_bar_theme(window, w.title_bar_theme.get());
    } else {
        let _: () = msg_send![window, setAppearance: ptr::null::<AnyObject>()];
    }
    caption::apply_zoom(&w);
}

unsafe fn constrained(window: *mut AnyObject, size: NSSize) -> NSSize {
    let min: NSSize = msg_send![window, contentMinSize];
    let max: NSSize = msg_send![window, contentMaxSize];
    NSSize::new(
        size.width.max(min.width).min(max.width),
        size.height.max(min.height).min(max.height),
    )
}

pub(super) unsafe fn constrained_frame(window: *mut AnyObject, frame: NSRect) -> NSRect {
    let content: NSRect = msg_send![window, contentRectForFrameRect: frame];
    let size = constrained(window, content.size);
    if size == content.size {
        return frame;
    }
    let adjusted: NSRect =
        msg_send![window, frameRectForContentRect: NSRect::new(content.origin, size)];
    NSRect::new(
        NSPoint::new(
            frame.origin.x,
            frame.origin.y + frame.size.height - adjusted.size.height,
        ),
        adjusted.size,
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_set_size_constraints(
    id: i32,
    min_width: i32,
    min_height: i32,
    max_width: i32,
    max_height: i32,
) -> i32 {
    let Some(w) = entry(id) else {
        return 0;
    };
    if is_quitting() || w.notch {
        return 0;
    }
    let win = w.window;
    let min = NSSize::new(min_width as f64, min_height as f64);
    let max = NSSize::new(
        if max_width == 0 {
            f64::MAX
        } else {
            max_width as f64
        },
        if max_height == 0 {
            f64::MAX
        } else {
            max_height as f64
        },
    );
    let _: () = msg_send![win, setContentMinSize: NSSize::new(0.0, 0.0)];
    let _: () = msg_send![win, setContentMaxSize: max];
    let _: () = msg_send![win, setContentMinSize: min];
    let style: usize = msg_send![win, styleMask];
    let zoomed: Bool = msg_send![win, isZoomed];
    let mini: Bool = msg_send![win, isMiniaturized];
    if style & FULLSCREEN == 0
        && !w.simple_fullscreen.active()
        && !w.simple_fullscreen.changing()
        && !zoomed.as_bool()
        && !mini.as_bool()
    {
        let frame: NSRect = msg_send![win, frame];
        let rect: NSRect = msg_send![win, contentRectForFrameRect: frame];
        let clamped = constrained(win, rect.size);
        if clamped != rect.size {
            let _: () = msg_send![win, setContentSize: clamped];
        }
    }
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_control(
    id: i32,
    command: i32,
    a: i32,
    b: i32,
    text: *const c_char,
) -> i32 {
    let Some(w) = entry(id) else {
        return 0;
    };
    if is_quitting() {
        return 0;
    }
    let win = w.window;
    let view = w.view;
    if w.notch {
        match command {
            SP_SIZE | SP_POSITION | SP_CENTER | SP_TOPMOST | SP_RESIZABLE | SP_DECORATIONS
            | SP_FULLSCREEN | SP_MIN_SIZE | SP_MAX_SIZE => return 0,
            SP_FOCUS => {
                let visible: Bool = msg_send![win, isVisible];
                if !visible.as_bool() {
                    return 0;
                }
                let _: () = msg_send![win, makeKeyWindow];
                let _: Bool = msg_send![win, makeFirstResponder: view];
                return 1;
            }
            _ => {}
        }
    }
    if (w.simple_fullscreen.active() || w.simple_fullscreen.changing())
        && matches!(command, SP_SIZE | SP_POSITION | SP_CENTER)
    {
        return 0;
    }
    match command {
        SP_TITLE => {
            let title = native_string(text);
            let _: () = msg_send![win, setTitle: &*title];
        }
        SP_SIZE => {
            let size = constrained(win, NSSize::new(a as f64, b as f64));
            let _: () = msg_send![win, setContentSize: size];
        }
        SP_POSITION => {
            let Some(top) = primary_top(screens()) else {
                return 0;
            };
            let _: () =
                msg_send![win, setFrameTopLeftPoint: NSPoint::new(a as f64, top - b as f64)];
        }
        SP_CENTER => {
            let _: () = msg_send![win, center];
        }
        SP_FOCUS => {
            let _: () = msg_send![win, makeKeyAndOrderFront: ptr::null::<AnyObject>()];
            let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
            let _: () = msg_send![app, activateIgnoringOtherApps: Bool::YES];
        }
        SP_TOPMOST => return window_order::set_topmost(&w, a != 0),
        SP_RESIZABLE => {
            if w.simple_fullscreen.defer_resizable(a != 0) {
                return 1;
            }
            let style: usize = msg_send![win, styleMask];
            let _: () = msg_send![win, setStyleMask: if a != 0 { style | RESIZABLE } else { style & !RESIZABLE }];
            caption::apply_zoom(&w);
        }
        SP_DECORATIONS => {
            if a != 0 && a != 1 {
                return 0;
            }
            let decorated = a != 0;
            if w.decorated.get() != decorated {
                w.decorated.set(decorated);
                apply_decorations(id);
                emit(id, SP_WINDOW_CHANGED, ptr::null(), ptr::null());
            }
        }
        SP_DECORATIONS_QUERY => return if w.decorated.get() { 1 } else { 2 },
        SP_FULLSCREEN => {
            if w.simple_fullscreen.changing()
                || w.simple_fullscreen.active() && !simple_fullscreen::apply(&w, false)
            {
                return 0;
            }
            fullscreen_target::request(&w, a != 0);
        }
        SP_MIN_SIZE => {
            let _: () = msg_send![win, setContentMinSize: NSSize::new(a as f64, b as f64)];
        }
        SP_MAX_SIZE => {
            let size = if a != 0 && b != 0 {
                NSSize::new(a as f64, b as f64)
            } else {
                NSSize::new(f64::MAX, f64::MAX)
            };
            let _: () = msg_send![win, setContentMaxSize: size];
        }
        SP_ZOOM => {
            let _: () = msg_send![view, setPageZoom: a as f64 / 100.0];
        }
        SP_NAVIGATE => {
            if text.is_null() || *text == 0 {
                return 0;
            }
            let address: *mut AnyObject = msg_send![class!(NSString), stringWithUTF8String: text];
            let url: *mut AnyObject = msg_send![class!(NSURL), URLWithString: address];
            if url.is_null() {
                return 0;
            }
            let request: *mut AnyObject = msg_send![class!(NSURLRequest), requestWithURL: url];
            let navigation: *mut AnyObject = msg_send![view, loadRequest: request];
            return (!navigation.is_null()) as i32;
        }
        SP_BACK => {
            let can: Bool = msg_send![view, canGoBack];
            if !can.as_bool() {
                return 0;
            }
            let _: *mut AnyObject = msg_send![view, goBack];
        }
        SP_FORWARD => {
            let can: Bool = msg_send![view, canGoForward];
            if !can.as_bool() {
                return 0;
            }
            let _: *mut AnyObject = msg_send![view, goForward];
        }
        SP_PRINT => {
            let info: *mut AnyObject = msg_send![class!(NSPrintInfo), sharedPrintInfo];
            let operation: *mut AnyObject = msg_send![view, printOperationWithPrintInfo: info];
            let _: Bool = msg_send![operation, runOperation];
        }
        _ => return 0,
    }
    1
}

thread_local! { static ATTENTION: std::cell::Cell<isize> = const { std::cell::Cell::new(0) }; }

#[no_mangle]
pub unsafe extern "C" fn sp_extra(id: i32, kind: i32, a: i32, text: *const c_char) -> i32 {
    if kind == SP_APP_ACTIONS {
        return app::set_actions(text);
    }
    let Some(w) = entry(id) else {
        return 0;
    };
    let win = w.window;
    let view = w.view;
    if kind == SP_BACKDROP && w.notch {
        return 0;
    }
    match kind {
        SP_IGNORE_CURSOR_EVENTS => {
            if a != 0 && a != 1 {
                return 0;
            }
            if a != 0 {
                cursor_grab::release_window(id);
            }
            let _: () = msg_send![win, setIgnoresMouseEvents: Bool::new(a != 0)];
        }
        SP_FOCUSABLE => {
            if (a != 0 && a != 1) || w.notch {
                return 0;
            }
            if a == 0 {
                cursor_grab::release_window(id);
            }
            w.focusable.set(a != 0);
            let key: Bool = msg_send![win, isKeyWindow];
            if a == 0 && key.as_bool() {
                let _: () = msg_send![win, resignKeyWindow];
            }
        }
        SP_VISIBLE_ON_ALL_WORKSPACES => {
            if !(0..=1).contains(&a) || w.notch {
                return 0;
            }
            let current: NSWindowCollectionBehavior = msg_send![win, collectionBehavior];
            // Preserve a policy that moves the window to the active Space.
            if a == 1 && current.contains(NSWindowCollectionBehavior::MoveToActiveSpace) {
                return 0;
            }
            let mut behavior = current;
            behavior.set(NSWindowCollectionBehavior::CanJoinAllSpaces, a == 1);
            if behavior == current {
                return 1;
            }
            let _: () = msg_send![win, setCollectionBehavior: behavior];
            let actual: NSWindowCollectionBehavior = msg_send![win, collectionBehavior];
            return i32::from(actual == behavior);
        }
        SP_OWNER => {
            let parent = if a == 0 { None } else { entry(a) };
            if a != 0 && (parent.is_none() || parent.as_ref().is_some_and(|p| p.window == win)) {
                return 0;
            }
            let owner = parent.as_ref().map_or(ptr::null_mut(), |p| p.window);
            let previous: *mut AnyObject = msg_send![win, parentWindow];
            if previous != owner {
                if !previous.is_null() {
                    let _: () = msg_send![previous, removeChildWindow: win];
                }
                if !owner.is_null() {
                    let _: () = msg_send![owner, addChildWindow: win, ordered: 1isize];
                }
            }
            let actual: *mut AnyObject = msg_send![win, parentWindow];
            return i32::from(actual == owner);
        }
        SP_PROGRESS | SP_PROGRESS_PAUSED | SP_PROGRESS_ERROR => return app::set_progress(kind, a),
        SP_TITLE_BAR_THEME => {
            if set_title_bar_theme(win, a) == 0 {
                return 0;
            }
            w.title_bar_theme.set(a);
        }
        SP_DROPS => {
            w.accepts_files.set(a != 0);
            if a != 0 {
                let values = [NSPasteboardTypeFileURL];
                let array: *mut AnyObject = msg_send![class!(NSArray), arrayWithObjects: values.as_ptr(), count: values.len()];
                let _: () = msg_send![view, registerForDraggedTypes: array];
            } else {
                super::delegate::disable_file_drag(&w);
            }
        }
        SP_BADGE => {
            let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
            let dock: *mut AnyObject = msg_send![app, dockTile];
            let label = if text.is_null() || *text == 0 {
                None
            } else {
                Some(native_string(text))
            };
            let label = label.as_ref().map_or(ptr::null(), |value| {
                (&**value as *const NSString).cast::<AnyObject>()
            });
            let _: () = msg_send![dock, setBadgeLabel: label];
        }
        SP_FLASH => {
            let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
            ATTENTION.with(|request| {
                if request.get() != 0 {
                    let _: () = msg_send![app, cancelUserAttentionRequest: request.get()];
                }
                let value = match a {
                    0 => 0,
                    2 => msg_send![app, requestUserAttention: 0usize], // NSCriticalRequest
                    _ => msg_send![app, requestUserAttention: 10usize], // NSInformationalRequest
                };
                request.set(value);
            });
        }
        SP_CLEAR_DATA => {
            if !(1..=3).contains(&a) {
                return 0;
            }
            let types: *mut AnyObject = msg_send![class!(NSMutableSet), set];
            if a & 1 != 0 {
                let _: () = msg_send![types, addObject: WKWebsiteDataTypeMemoryCache];
                let _: () = msg_send![types, addObject: WKWebsiteDataTypeDiskCache];
            }
            if a & 2 != 0 {
                let _: () = msg_send![types, addObject: WKWebsiteDataTypeCookies];
            }
            return clear_website_data(view, types, || {});
        }
        SP_BACKDROP => return backdrop(id, a, text),
        _ => return 0,
    }
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_clear_all(
    id: i32,
    ticket: i64,
    callback: Option<unsafe extern "C" fn(i64, i32)>,
) -> i32 {
    let (Some(window), Some(callback)) = (entry(id), callback) else {
        return 0;
    };
    let types: *mut AnyObject = msg_send![class!(WKWebsiteDataStore), allWebsiteDataTypes];
    clear_website_data(window.view, types, move || callback(ticket, 0))
}

unsafe fn clear_website_data(
    view: *mut AnyObject,
    types: *mut AnyObject,
    completion: impl Fn() + 'static,
) -> i32 {
    if view.is_null() || types.is_null() {
        return 0;
    }
    let config: *mut AnyObject = msg_send![view, configuration];
    let store: *mut AnyObject = msg_send![config, websiteDataStore];
    if store.is_null() {
        return 0;
    }
    let past: *mut AnyObject = msg_send![class!(NSDate), distantPast];
    let done = RcBlock::new(completion);
    let _: () =
        msg_send![store, removeDataOfTypes: types, modifiedSince: past, completionHandler: &*done];
    1
}

unsafe fn backdrop(id: i32, enabled: i32, text: *const c_char) -> i32 {
    let Some(w) = entry(id) else {
        return 0;
    };
    let win = w.window;
    let view = w.view;
    let current = w.backdrop.get();
    if enabled == 0 {
        if current.is_null() {
            return 1;
        }
        let responder: *mut AnyObject = msg_send![win, firstResponder];
        let _: () = msg_send![current, removeFromSuperview];
        w.backdrop.set(ptr::null_mut());
        let _: () = msg_send![view, removeFromSuperview];
        let _: () = msg_send![win, setContentView: view];
        if responder == view {
            let _: Bool = msg_send![win, makeFirstResponder: view];
        }
        return 1;
    }
    if enabled != 1 {
        return 0;
    }
    let Some(material) = parse_material(text) else {
        return 0;
    };
    let effect = if current.is_null() {
        let responder: *mut AnyObject = msg_send![win, firstResponder];
        let bounds: NSRect = msg_send![view, bounds];
        let container: *mut AnyObject = msg_send![class!(NSView), alloc];
        let container: *mut AnyObject = msg_send![container, initWithFrame: bounds];
        let _: () = msg_send![view, setAutoresizingMask: 18usize];
        let _: () = msg_send![win, setContentView: container];
        let effect: *mut AnyObject = msg_send![class!(NSVisualEffectView), alloc];
        let effect: *mut AnyObject = msg_send![effect, initWithFrame: bounds];
        let _: () = msg_send![effect, setAutoresizingMask: 18usize];
        let _: () = msg_send![effect, setBlendingMode: 0isize];
        let _: () = msg_send![effect, setState: 0isize];
        let _: () = msg_send![container, addSubview: effect];
        let _: () = msg_send![view, setFrame: bounds];
        let _: () = msg_send![container, addSubview: view];
        w.backdrop.set(effect);
        if responder == view {
            let _: Bool = msg_send![win, makeFirstResponder: view];
        }
        let _: () = msg_send![effect, release];
        let _: () = msg_send![container, release];
        effect
    } else {
        current
    };
    let material = if material > 0 {
        material as isize
    } else {
        let fresh: *mut AnyObject = msg_send![class!(NSVisualEffectView), new];
        let material: isize = msg_send![fresh, material];
        let _: () = msg_send![fresh, release];
        material
    };
    let _: () = msg_send![effect, setMaterial: material];
    1
}

unsafe fn parse_material(text: *const c_char) -> Option<libc::c_long> {
    let mut end = ptr::null_mut();
    let material = if text.is_null() || *text == 0 {
        0
    } else {
        libc::strtol(text, &mut end, 10)
    };
    if (!end.is_null() && *end != 0)
        || !matches!(
            material,
            -1 | 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 10 | 11 | 12 | 13 | 15 | 17 | 18 | 21 | 22
        )
    {
        None
    } else {
        Some(material)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn material_validation_matches_supported_appkit_values() {
        unsafe {
            assert_eq!(Some(0), parse_material(ptr::null()));
            assert_eq!(Some(-1), parse_material(c"-1".as_ptr()));
            assert_eq!(Some(22), parse_material(c"22".as_ptr()));
            assert_eq!(None, parse_material(c"8".as_ptr()));
            assert_eq!(None, parse_material(c"1x".as_ptr()));
            assert_eq!(None, parse_material(c"99999999999999999999999".as_ptr()));
        }
    }

    #[test]
    fn missing_windows_cannot_be_controlled_or_inspected() {
        unsafe {
            let id = i32::MAX;
            let mut info = sp_window_info::default();
            let mut placement = sp_placement_info::default();
            assert_eq!(0, sp_control(id, SP_SIZE, 100, 100, ptr::null()));
            assert_eq!(0, sp_set_size_constraints(id, 1, 1, 0, 0));
            assert_eq!(0, sp_extra(id, SP_OWNER, 0, ptr::null()));
            assert_eq!(0, sp_inspect(id, &mut info));
            assert_eq!(0, sp_placement_geometry(id, 0, &mut placement));
        }
    }
}

pub(super) unsafe fn screens() -> *mut AnyObject {
    msg_send![class!(NSScreen), screens]
}

pub(super) unsafe fn primary_top(screens: *mut AnyObject) -> Option<f64> {
    if screens.is_null() {
        return None;
    }
    let first: *mut AnyObject = msg_send![screens, firstObject];
    if first.is_null() {
        return None;
    }
    let frame: NSRect = msg_send![first, frame];
    Some(frame.origin.y + frame.size.height)
}

#[no_mangle]
pub unsafe extern "C" fn sp_placement_geometry(
    id: i32,
    relative_to_tray: i32,
    out: *mut sp_placement_info,
) -> i32 {
    let Some(w) = entry(id) else {
        return 0;
    };
    if out.is_null() || is_quitting() || w.notch {
        return 0;
    }
    let list = screens();
    let Some(top) = primary_top(list) else {
        return 0;
    };
    let first: *mut AnyObject = msg_send![list, firstObject];
    let current: *mut AnyObject = msg_send![w.window, screen];
    let mut screen = if current.is_null() { first } else { current };
    let mut icon = NSRect::new(NSPoint::new(0.0, 0.0), NSSize::new(0.0, 0.0));
    if relative_to_tray != 0 {
        let button = services::tray_button();
        if button.is_null() {
            return 0;
        }
        let button_window: *mut AnyObject = msg_send![button, window];
        if button_window.is_null() {
            return 0;
        }
        screen = msg_send![button_window, screen];
        let bounds: NSRect = msg_send![button, bounds];
        if screen.is_null() || bounds.size.width <= 0.0 || bounds.size.height <= 0.0 {
            return 0;
        }
        let rect: NSRect = msg_send![button, convertRect: bounds, toView: ptr::null::<AnyObject>()];
        icon = msg_send![button_window, convertRectToScreen: rect];
    }
    let work: NSRect = msg_send![screen, visibleFrame];
    let frame: NSRect = msg_send![w.window, frame];
    if work.size.width <= 0.0
        || work.size.height <= 0.0
        || frame.size.width <= 0.0
        || frame.size.height <= 0.0
    {
        return 0;
    }
    *out = sp_placement_info {
        work: sp_placement_rect {
            x: work.origin.x as i32,
            y: (top - work.origin.y - work.size.height) as i32,
            width: work.size.width as i32,
            height: work.size.height as i32,
        },
        icon: sp_placement_rect {
            x: icon.origin.x as i32,
            y: (top - icon.origin.y - icon.size.height) as i32,
            width: icon.size.width as i32,
            height: icon.size.height as i32,
        },
        width: frame.size.width as i32,
        height: frame.size.height as i32,
        offset_x: 0,
        offset_y: 0,
    };
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_displays(id: i32, context: *mut c_void, reply: sp_display_fn) -> i32 {
    let Some(w) = entry(id) else {
        return 0;
    };
    let window = w.window;
    let Some(reply) = reply else {
        return 0;
    };
    if window.is_null() || is_quitting() {
        return 0;
    }
    let list = screens();
    let Some(top) = primary_top(list) else {
        return 0;
    };
    let count: usize = msg_send![list, count];
    let first: *mut AnyObject = msg_send![list, firstObject];
    let current: *mut AnyObject = msg_send![window, screen];
    for index in 0..count {
        let screen: *mut AnyObject = msg_send![list, objectAtIndex: index];
        let rect: NSRect = msg_send![screen, frame];
        let work: NSRect = msg_send![screen, visibleFrame];
        let scale: f64 = msg_send![screen, backingScaleFactor];
        let name: *mut AnyObject = msg_send![screen, localizedName];
        let name = if name.is_null() {
            ptr::null()
        } else {
            msg_send![name, UTF8String]
        };
        let info = sp_display_info {
            x: rect.origin.x as i32,
            y: (top - rect.origin.y - rect.size.height) as i32,
            width: rect.size.width as i32,
            height: rect.size.height as i32,
            work_x: work.origin.x as i32,
            work_y: (top - work.origin.y - work.size.height) as i32,
            work_width: work.size.width as i32,
            work_height: work.size.height as i32,
            scale_percent: (scale * 100.0) as i32,
            primary: i32::from(screen == first),
            current: i32::from(screen == current),
        };
        reply(context, name, &info);
    }
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_inspect(id: i32, out: *mut sp_window_info) -> i32 {
    let Some(w) = entry(id) else {
        return 0;
    };
    let window = w.window;
    let view = w.view;
    if window.is_null() || view.is_null() || out.is_null() {
        return 0;
    }
    let Some(top) = primary_top(screens()) else {
        return 0;
    };
    let frame: NSRect = msg_send![window, frame];
    let content: NSRect = msg_send![window, contentRectForFrameRect: frame];
    let style: usize = msg_send![window, styleMask];
    let level: isize = msg_send![window, level];
    let visible: Bool = msg_send![window, isVisible];
    let focused: Bool = msg_send![window, isKeyWindow];
    let minimized: Bool = msg_send![window, isMiniaturized];
    let maximized: Bool = msg_send![window, isZoomed];
    let zoom: f64 = msg_send![view, pageZoom];
    let back: Bool = msg_send![view, canGoBack];
    let forward: Bool = msg_send![view, canGoForward];
    *out = sp_window_info {
        x: frame.origin.x as i32,
        y: (top - frame.origin.y - frame.size.height) as i32,
        width: content.size.width as i32,
        height: content.size.height as i32,
        visible: i32::from(visible.as_bool()),
        focused: i32::from(focused.as_bool()),
        minimized: i32::from(minimized.as_bool()),
        maximized: i32::from(maximized.as_bool()),
        fullscreen: if w.simple_fullscreen.active() || w.simple_fullscreen.changing() {
            2
        } else {
            i32::from(style & FULLSCREEN != 0)
        },
        topmost: i32::from(window_order::is_topmost(level)),
        resizable: i32::from(style & (1 << 3) != 0),
        zoom: (zoom * 100.0 + 0.5) as i32,
        can_back: i32::from(back.as_bool()),
        can_forward: i32::from(forward.as_bool()),
    };
    1
}
