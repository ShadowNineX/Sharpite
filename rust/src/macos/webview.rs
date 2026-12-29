//! WKWebView hosting and application-owned window lifetime.
use super::*;
use objc2::{class, msg_send, runtime::Bool, sel, MainThreadMarker};
use objc2_foundation::{NSOperatingSystemVersion, NSPoint, NSRect, NSSize, NSString};
use std::collections::HashSet;
use std::ffi::{c_void, CStr};
use std::ptr::null;

type Obj = *mut AnyObject;

thread_local! {
    static PRIVATE_WEBVIEWS: RefCell<HashSet<i32>> = RefCell::new(HashSet::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_private_webview_prepare(id: i32) -> i32 {
    if id <= 0
        || MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || entry(id).is_some()
    {
        return 0;
    }
    let class = class!(WKWebsiteDataStore);
    let can_create: Bool = msg_send![class, respondsToSelector: sel!(nonPersistentDataStore)];
    let can_verify: Bool = msg_send![class, instancesRespondToSelector: sel!(isPersistent)];
    if !can_create.as_bool() || !can_verify.as_bool() {
        return 0;
    }
    PRIVATE_WEBVIEWS.with_borrow_mut(|ids| ids.insert(id) as i32)
}

#[no_mangle]
pub extern "C" fn sp_private_webview_cancel(id: i32) {
    take_private_webview(id);
}

fn take_private_webview(id: i32) -> bool {
    PRIVATE_WEBVIEWS.with_borrow_mut(|ids| ids.remove(&id))
}

#[link(name = "WebKit", kind = "framework")]
extern "C" {}
extern "C" {
    fn CC_SHA256(data: *const c_void, len: u32, digest: *mut u8) -> *mut u8;
}

unsafe fn string(text: *const c_char) -> Obj {
    let value = if text.is_null() { c"".as_ptr() } else { text };
    msg_send![class!(NSString),stringWithUTF8String:value]
}

unsafe fn profile_store(profile: *const c_char) -> Obj {
    let bytes = CStr::from_ptr(profile).to_bytes();
    if bytes.len() > u32::MAX as usize || !bytes.iter().all(u8::is_ascii_alphanumeric) {
        return null_mut();
    }
    let available: Bool =
        msg_send![class!(WKWebsiteDataStore),respondsToSelector:sel!(dataStoreForIdentifier:)];
    if !available.as_bool() {
        return null_mut();
    }
    // The existing profile UUID is the first 16 digest bytes in network order.
    let mut digest = [0u8; 32];
    CC_SHA256(profile.cast(), bytes.len() as u32, digest.as_mut_ptr());
    let uuid: Obj = msg_send![class!(NSUUID), alloc];
    let uuid: Obj = msg_send![uuid,initWithUUIDBytes:digest.as_ptr()];
    let store: Obj = msg_send![class!(WKWebsiteDataStore),dataStoreForIdentifier:uuid];
    let _: () = msg_send![uuid, release];
    store
}

unsafe fn private_store() -> Obj {
    let store: Obj = msg_send![class!(WKWebsiteDataStore), nonPersistentDataStore];
    if store.is_null() {
        return null_mut();
    }
    let persistent: Bool = msg_send![store, isPersistent];
    if persistent.as_bool() {
        return null_mut();
    }
    store
}

unsafe fn uses_store(config: Obj, store: Obj) -> bool {
    if config.is_null() {
        return false;
    }
    let actual: Obj = msg_send![config, websiteDataStore];
    actual == store
}

#[no_mangle]
pub unsafe extern "C" fn sp_create_window(
    id: i32,
    title: *const c_char,
    width: i32,
    height: i32,
    url: *const c_char,
    init_js: *const c_char,
    transparent: i32,
    borderless: i32,
    profile: *const c_char,
    theme: i32,
) -> i32 {
    create_window(
        id,
        title,
        width,
        height,
        url,
        init_js,
        transparent,
        borderless,
        profile,
        theme,
        false,
        None,
        take_private_webview(id),
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_create_window_without_javascript(
    id: i32,
    title: *const c_char,
    width: i32,
    height: i32,
    url: *const c_char,
    _init_js: *const c_char,
    transparent: i32,
    borderless: i32,
    profile: *const c_char,
    theme: i32,
) -> i32 {
    create_window(
        id,
        title,
        width,
        height,
        url,
        null(),
        transparent,
        borderless,
        profile,
        theme,
        true,
        None,
        take_private_webview(id),
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_create_window_with_user_agent(
    id: i32,
    title: *const c_char,
    width: i32,
    height: i32,
    url: *const c_char,
    init_js: *const c_char,
    transparent: i32,
    borderless: i32,
    profile: *const c_char,
    theme: i32,
    user_agent: *const c_char,
    disable_javascript: i32,
) -> i32 {
    let private = take_private_webview(id);
    if user_agent.is_null() || !(0..=1).contains(&disable_javascript) {
        return 0;
    }
    let Ok(user_agent) = CStr::from_ptr(user_agent).to_str() else {
        return 0;
    };
    if !(1..=1024).contains(&user_agent.len())
        || user_agent.starts_with(' ')
        || user_agent.ends_with(' ')
        || !user_agent.bytes().all(|byte| (0x20..=0x7e).contains(&byte))
    {
        return 0;
    }
    create_window(
        id,
        title,
        width,
        height,
        url,
        init_js,
        transparent,
        borderless,
        profile,
        theme,
        disable_javascript == 1,
        Some(user_agent),
        private,
    )
}

#[allow(clippy::too_many_arguments)]
unsafe fn create_window(
    id: i32,
    title: *const c_char,
    width: i32,
    height: i32,
    url: *const c_char,
    init_js: *const c_char,
    transparent: i32,
    borderless: i32,
    profile: *const c_char,
    theme: i32,
    disable_javascript: bool,
    user_agent: Option<&str>,
    private: bool,
) -> i32 {
    if !is_initialized()
        || is_quitting()
        || !activation_policy::permits_windows()
        || id <= 0
        || entry(id).is_some()
        || url.is_null()
        || width <= 0
        || height <= 0
    {
        return 0;
    }
    let target: Obj = msg_send![class!(NSURL),URLWithString:string(url)];
    if target.is_null() {
        return 0;
    }
    let store = if private {
        private_store()
    } else if !profile.is_null() && *profile != 0 {
        let store = profile_store(profile);
        if store.is_null() {
            return 0;
        }
        store
    } else {
        null_mut()
    };
    if private && store.is_null() {
        return 0;
    }
    let config: Obj = msg_send![class!(WKWebViewConfiguration), new];
    if config.is_null() {
        return 0;
    }
    if private {
        let _: () = msg_send![config, setWebsiteDataStore: store];
        if !uses_store(config, store) {
            let _: () = msg_send![config, release];
            return 0;
        }
    }
    if !minimum_font_size::apply_prepared(id, config)
        || inactive_scheduling::requested(id)
            .is_some_and(|policy| !inactive_scheduling::apply(config, policy))
    {
        let _: () = msg_send![config, release];
        return 0;
    }
    if disable_javascript && !disable_page_scripts(config) {
        let _: () = msg_send![config, release];
        return 0;
    }
    let rect = NSRect::new(
        NSPoint::new(0., 0.),
        NSSize::new(width.into(), height.into()),
    );
    let panel = notch::prepared(id);
    let title_bar = title_bar::take(id);
    let prevent_fullscreen_escape = fullscreen_escape::take_prepared(id);
    if panel && (title_bar.is_some() || prevent_fullscreen_escape) {
        let _: () = msg_send![config, release];
        return 0;
    }
    let win: Obj = if panel {
        notch::create(id, rect)
    } else {
        let win: Obj = msg_send![delegate::window_class(), alloc];
        let style = title_bar::style_mask(
            if borderless != 0 { 12usize } else { 15usize },
            title_bar,
            borderless == 0,
        );
        msg_send![win,initWithContentRect:rect,styleMask:style,backing:2usize,defer:Bool::NO]
    };
    if win.is_null() {
        let _: () = msg_send![config, release];
        return 0;
    }
    if !tabbing::apply(id, win, !panel && borderless == 0 && transparent == 0)
        || !window_shadow::apply_prepared(id, win, panel)
        || !window_order::apply_prepared(id, win, panel)
    {
        if panel {
            notch::closed(id);
        }
        let _: () = msg_send![win, release];
        let _: () = msg_send![config, release];
        return 0;
    }
    let _: () = msg_send![win,setReleasedWhenClosed:Bool::NO];
    let block_downloads = download_policy::prepared(id);
    let browser_downloads = browser_downloads::take(id).filter(|_| !block_downloads);
    let handler_class = if browser_downloads.is_some() {
        browser_downloads::delegate_class()
    } else if block_downloads {
        download_policy::delegate_class()
    } else {
        delegate::delegate_class()
    };
    let handler: Obj = msg_send![handler_class, new];
    if !private && !store.is_null() {
        let _: () = msg_send![config,setWebsiteDataStore:store];
    }
    assets::open_window(id);
    assets::register_schemes(config, handler);
    if !disable_javascript {
        let controller: Obj = msg_send![config, userContentController];
        let _: () = msg_send![controller,addScriptMessageHandler:handler,name:&*NSString::from_str("sharpite")];
        if !init_js.is_null() {
            let script: Obj = msg_send![class!(WKUserScript), alloc];
            let script: Obj = msg_send![script,initWithSource:string(init_js),injectionTime:0isize,forMainFrameOnly:Bool::YES];
            let _: () = msg_send![controller,addUserScript:script];
            let _: () = msg_send![script, release];
        }
    }
    let view: Obj = msg_send![delegate::view_class(), alloc];
    let view: Obj = msg_send![view,initWithFrame:rect,configuration:config];
    let _: () = msg_send![config, release];
    let wrong_private_store = private && !view.is_null() && {
        let actual: Obj = msg_send![view, configuration];
        !uses_store(actual, store)
    };
    if view.is_null()
        || wrong_private_store
        || user_agent.is_some_and(|agent| !set_user_agent(view, agent))
        || (link_preview::disabled(id) && !link_preview::apply(view))
        || !webview_gestures::apply_prepared(id, view)
    {
        if panel {
            notch::closed(id);
        }
        assets::close_window(id);
        if !view.is_null() {
            let _: () = msg_send![view, release];
        }
        let _: () = msg_send![handler, release];
        let _: () = msg_send![win, release];
        return 0;
    }
    let w = Rc::new(WindowEntry {
        id,
        window: win,
        view,
        delegate: handler,
        title_bar_theme: Cell::new(theme),
        title_bar: title_bar::State::new(title_bar),
        decorated: Cell::new(borderless == 0),
        caption_buttons: Cell::new([None; 3]),
        fullscreen_transition: Cell::new(false),
        prevent_fullscreen_escape,
        fullscreen_pending: Cell::new(None),
        fullscreen_request: Cell::new(None),
        fullscreen_original_origin: Cell::new(None),
        simple_fullscreen: simple_fullscreen::State::default(),
        dismissal: transient_hide::Policy::take_prepared(id),
        focusable: Cell::new(true),
        input_blocker: input_enabled::InputBlocker::default(),
        cursor_appearance: cursor_appearance::State::default(),
        accepts_files: Cell::new(false),
        accept_first_mouse: first_mouse::enabled(id),
        block_downloads,
        browser_downloads,
        backdrop: Cell::new(null_mut()),
        notch: panel,
    });
    let _: () = msg_send![view,setNavigationDelegate:handler];
    delegate::observe_view(&w, true);
    if transparent != 0 {
        let clear: Obj = msg_send![class!(NSColor), clearColor];
        let available: Bool = msg_send![view,respondsToSelector:sel!(setUnderPageBackgroundColor:)];
        if available.as_bool() {
            let _: () = msg_send![view,setUnderPageBackgroundColor:clear];
        }
        let _: () = msg_send![win,setOpaque:Bool::NO];
        let _: () = msg_send![win,setBackgroundColor:clear];
    }
    let _: () = msg_send![win,setTitle:string(title)];
    window::set_title_bar_theme(win, theme);
    let _: () = msg_send![win,setContentView:view];
    title_bar::apply_properties(&w);
    let _: () = msg_send![win,setDelegate:handler];
    WINDOWS.with_borrow_mut(|windows| windows.insert(id, w.clone()));
    let enabled = emit(id, SP_PERMISSION, c"enabled".as_ptr(), c"".as_ptr()) == 1;
    if is_quitting() || entry(id).is_none_or(|current| !Rc::ptr_eq(&current, &w)) {
        return 0;
    }
    if enabled {
        let process: Obj = msg_send![class!(NSProcessInfo), processInfo];
        let supported: Bool = msg_send![process, isOperatingSystemAtLeastVersion: NSOperatingSystemVersion {
            majorVersion: 12, minorVersion: 0, patchVersion: 0
        }];
        let current: Obj = msg_send![view, UIDelegate];
        if supported.as_bool() && current.is_null() {
            let _: () = msg_send![view, setUIDelegate: handler];
        }
        let installed: Obj = msg_send![view, UIDelegate];
        if installed != handler {
            // This window has not navigated yet. Tear it down without asking
            // the app to approve a close or replacing another delegate.
            let _: () = msg_send![win, close];
            return 0;
        }
    }
    if title_bar::apply_prepared_traffic_lights(&w) == 0 {
        let _: () = msg_send![win, close];
        return 0;
    }
    if panel {
        notch::attach(id)
    } else {
        let _: () = msg_send![win, center];
        let _: () = msg_send![win,makeKeyAndOrderFront:null_mut::<AnyObject>()];
    }
    let request: Obj = msg_send![class!(NSURLRequest),requestWithURL:target];
    let _: Obj = msg_send![view,loadRequest:request];
    1
}

unsafe fn set_user_agent(view: Obj, user_agent: &str) -> bool {
    let can_set: Bool = msg_send![view, respondsToSelector: sel!(setCustomUserAgent:)];
    let can_get: Bool = msg_send![view, respondsToSelector: sel!(customUserAgent)];
    if !can_set.as_bool() || !can_get.as_bool() {
        return false;
    }
    let value = NSString::from_str(user_agent);
    let _: () = msg_send![view, setCustomUserAgent: &*value];
    let actual: Obj = msg_send![view, customUserAgent];
    if actual.is_null() {
        return false;
    }
    let same: Bool = msg_send![actual, isEqualToString: &*value];
    same.as_bool()
}

unsafe fn disable_page_scripts(config: Obj) -> bool {
    let can_get: Bool = msg_send![config, respondsToSelector: sel!(defaultWebpagePreferences)];
    let can_set: Bool = msg_send![config, respondsToSelector: sel!(setDefaultWebpagePreferences:)];
    if !can_get.as_bool() || !can_set.as_bool() {
        return false;
    }
    let preferences: Obj = msg_send![config, defaultWebpagePreferences];
    if preferences.is_null() {
        return false;
    }
    let can_set: Bool =
        msg_send![preferences, respondsToSelector: sel!(setAllowsContentJavaScript:)];
    let can_get: Bool = msg_send![preferences, respondsToSelector: sel!(allowsContentJavaScript)];
    if !can_set.as_bool() || !can_get.as_bool() {
        return false;
    }
    let _: () = msg_send![preferences, setAllowsContentJavaScript: Bool::NO];
    let _: () = msg_send![config, setDefaultWebpagePreferences: preferences];
    let configured: Obj = msg_send![config, defaultWebpagePreferences];
    if configured.is_null() {
        return false;
    }
    let allowed: Bool = msg_send![configured, allowsContentJavaScript];
    !allowed.as_bool()
}

#[no_mangle]
pub unsafe extern "C" fn sp_send(id: i32, message: *const c_char) {
    let Some(w) = entry(id) else { return };
    if message.is_null() {
        return;
    }
    let value = string(message);
    if value.is_null() {
        return;
    }
    let array: Obj = msg_send![class!(NSArray),arrayWithObject:value];
    let data: Obj = msg_send![class!(NSJSONSerialization),dataWithJSONObject:array,options:0usize,error:null_mut::<Obj>()];
    if data.is_null() {
        return;
    }
    let bytes: *const u8 = msg_send![data, bytes];
    let len: usize = msg_send![data, length];
    if bytes.is_null() {
        return;
    }
    let Ok(payload) = std::str::from_utf8(std::slice::from_raw_parts(bytes, len)) else {
        return;
    };
    let js = NSString::from_str(&format!("globalThis.__sharpiteReceive({payload}[0])"));
    let _: () = msg_send![w.view,evaluateJavaScript:&*js,completionHandler:null::<block2::DynBlock<dyn Fn(Obj,Obj)>>()];
}

#[no_mangle]
pub unsafe extern "C" fn sp_show(id: i32) {
    let Some(w) = entry(id) else { return };
    w.dismissal.cancel_focus_loss();
    if w.notch {
        if notch::sp_notch_show(id) == 0 {
            return;
        }
    } else {
        let _: () = msg_send![w.window,makeKeyAndOrderFront:null_mut::<AnyObject>()];
        let _: () = msg_send![app::application(),activateIgnoringOtherApps:Bool::YES];
    }
    emit(id, SP_WINDOW_CHANGED, null(), null());
}

#[no_mangle]
pub unsafe extern "C" fn sp_hide(id: i32) {
    let Some(w) = entry(id) else { return };
    w.dismissal.cancel_focus_loss();
    cursor_grab::release_window(id);
    if w.notch {
        if notch::sp_notch_hide(id) == 0 {
            return;
        }
    } else {
        let _: () = msg_send![w.window,orderOut:null_mut::<AnyObject>()];
    }
    emit(id, SP_WINDOW_CHANGED, null(), null());
}

#[no_mangle]
pub unsafe extern "C" fn sp_close(id: i32) {
    if let Some(w) = entry(id) {
        if is_quitting() || emit(id, SP_CLOSING, null(), null()) == 0 {
            cursor_grab::release_window(id);
            input_enabled::detach(&w);
            if entry(id).is_some_and(|current| Rc::ptr_eq(&current, &w)) {
                let _: () = msg_send![w.window, close];
            }
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_reload(id: i32) {
    if let Some(w) = entry(id) {
        let _: Obj = msg_send![w.view, reload];
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_action(id: i32, action: i32) {
    let Some(w) = entry(id).filter(|w| {
        !is_quitting() && !w.notch && !w.simple_fullscreen.active()
            && !w.simple_fullscreen.changing()
    }) else {
        return;
    };
    let win = w.window;
    let nil = null_mut::<AnyObject>();
    match action {
        SP_DRAG => app::drag(win),
        SP_MINIMIZE => {
            cursor_grab::release_window(id);
            let _: () = msg_send![win,miniaturize:nil];
        }
        SP_MAXIMIZE | SP_RESTORE | SP_TOGGLE_MAXIMIZE => {
            if action == SP_RESTORE {
                let mini: Bool = msg_send![win, isMiniaturized];
                if mini.as_bool() {
                    let _: () = msg_send![win,deminiaturize:nil];
                }
            }
            let zoom: Bool = msg_send![win, isZoomed];
            if action == SP_TOGGLE_MAXIMIZE || zoom.as_bool() != (action == SP_MAXIMIZE) {
                let _: () = msg_send![win,zoom:nil];
            }
        }
        _ => {}
    }
}
