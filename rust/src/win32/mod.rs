//! Native WebView2 bridge. The C# host owns HWNDs, the message pump and
//! application policy. COM objects and window registrations stay on its STA.
use crate::abi::*;
use std::cell::{Cell, RefCell};
use std::collections::{BTreeMap, BTreeSet};
use std::ffi::{c_char, c_void, CStr, CString};
use std::rc::Rc;
use webview2_com::{self as wv, Microsoft::Web::WebView2::Win32::*};
use windows::core::{Interface, Result, BOOL, GUID, HRESULT, HSTRING, PCWSTR, PWSTR};
use windows::Win32::Foundation::*;

mod assets;
mod composition;
mod composition_drop;
mod composition_input;
#[cfg(all(feature = "windows-devtools-fixture", debug_assertions))]
mod devtools_fixture;
mod events;
mod downloads;
mod file_drop;
mod profile_cookies;
mod stream;
mod transient_escape;

#[no_mangle]
pub unsafe extern "C" fn sp_winui_show(
    owner: isize,
    anchor: isize,
    source: isize,
    generation: isize,
) -> i32 {
    sharpite_winui_tray::show(owner, anchor, source, generation) as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_winui_hide() {
    sharpite_winui_tray::hide();
}

#[no_mangle]
pub unsafe extern "C" fn sp_winui_shutdown() {
    sharpite_winui_tray::shutdown();
}

thread_local! {
    static WINDOWS: RefCell<BTreeMap<i32, Rc<Window>>> = const { RefCell::new(BTreeMap::new()) };
    static EVENTS: Cell<sp_event_fn> = const { Cell::new(None) };
    static ASSETS: Cell<sp_asset_fn> = const { Cell::new(None) };
    static UPLOADS: Cell<sp_upload_fn> = const { Cell::new(None) };
    static PREPARED_ALPHA_MASKS: RefCell<BTreeMap<i32, Vec<u8>>> = const { RefCell::new(BTreeMap::new()) };
}

#[derive(Default)]
struct Window {
    id: i32,
    hwnd: HWND,
    url: HSTRING,
    script: HSTRING,
    user_agent: HSTRING,
    transparent: bool,
    borderless: bool,
    disable_general_autofill: bool,
    disable_javascript: bool,
    in_private: bool,
    private_profile: Option<HSTRING>,
    disable_downloads: bool,
    download_policy: Option<downloads::Policy>,
    disable_zoom_controls: bool,
    disable_browser_accelerator_keys: bool,
    swipe_navigation: Option<bool>,
    password_autosave: Option<bool>,
    non_client_regions: Option<bool>,
    drops: Cell<bool>,
    browser_file_drop: RefCell<Option<Rc<file_drop::Callback>>>,
    bounds: Cell<RECT>,
    controller: RefCell<Option<ICoreWebView2Controller>>,
    composition: RefCell<Option<composition::Surface>>,
    composition_enabled: bool,
    composition_drop: RefCell<Option<composition_drop::Registration>>,
    composition_drop_busy: Cell<bool>,
    composition_drop_detach: Cell<bool>,
    composition_busy: Cell<bool>,
    composition_deferred_close: RefCell<Option<ICoreWebView2Controller>>,
    composition_input: RefCell<Option<Rc<composition_input::Route>>>,
    web: RefCell<Option<ICoreWebView2>>,
    handlers: Cell<events::Handlers>,
    escape: transient_escape::Callback,
    latest: Cell<u64>,
    committed: Cell<u64>,
    error_page: Cell<bool>,
    denied: RefCell<BTreeSet<u64>>,
    requests: RefCell<BTreeMap<i32, assets::Pending>>,
}

fn window(id: i32) -> Option<Rc<Window>> {
    WINDOWS.with_borrow(|map| map.get(&id).cloned())
}

impl Window {
    fn active(&self) -> bool {
        window(self.id).is_some_and(|w| std::ptr::eq(w.as_ref(), self))
    }
    fn web(&self) -> Option<ICoreWebView2> {
        self.web.borrow().clone()
    }
    fn controller(&self) -> Option<ICoreWebView2Controller> {
        self.controller.borrow().clone()
    }

    fn emit(&self, kind: i32, value: &str, source: &str) -> i32 {
        if !self.active() {
            return 0;
        }
        emit(self.id, kind, value, source)
    }

    fn error(&self, reason: &str) {
        self.emit(SP_ERROR, reason, "");
    }

    fn init_error(&self, fixed: bool, reason: &str, result: HRESULT) {
        self.error(&initialization_error(fixed, reason, result))
    }
}

fn initialization_error(fixed: bool, reason: &str, result: HRESULT) -> String {
    if !fixed {
        return format!("{reason} (0x{:08X})", result.0);
    }
    format!("{reason} for the Fixed Version runtime (0x{:08X}). Check the runtime files, architecture and permissions, and the writable WebView2 profile.",result.0)
}

fn emit(id: i32, kind: i32, value: &str, source: &str) -> i32 {
    let Some(callback) = EVENTS.get() else {
        return 0;
    };
    let (Ok(value), Ok(source)) = (CString::new(value), CString::new(source)) else {
        return 0;
    };
    unsafe { callback(id, kind, value.as_ptr(), source.as_ptr()) }
}

unsafe fn utf8<'a>(p: *const c_char) -> &'a str {
    if p.is_null() {
        ""
    } else {
        CStr::from_ptr(p).to_str().unwrap_or_default()
    }
}

unsafe fn string(get: impl FnOnce(*mut PWSTR) -> Result<()>) -> Result<String> {
    let mut p = PWSTR::null();
    let result = get(&mut p);
    let s = wv::take_pwstr(p);
    result.map(|_| s)
}

#[no_mangle]
pub extern "C" fn sp_webview_module() -> usize {
    extern "C" {
        static __ImageBase: u8;
    }
    std::ptr::addr_of!(__ImageBase) as usize
}

#[no_mangle]
pub extern "C" fn sp_supports_upload() -> i32 {
    1
}

#[no_mangle]
pub extern "C" fn sp_init(event: sp_event_fn, asset: sp_asset_fn, upload: sp_upload_fn) -> i32 {
    if event.is_none()
        || asset.is_none()
        || upload.is_none()
        || !WINDOWS.with_borrow(|m| m.is_empty())
    {
        return 0;
    }
    EVENTS.set(event);
    ASSETS.set(asset);
    UPLOADS.set(upload);
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_detach(id: i32) {
    // Drop registry borrows before completing a request or calling COM. Those
    // calls may run another callback and the managed host may close a window.
    let Some(w) = WINDOWS.with_borrow_mut(|m| m.remove(&id)) else {
        return;
    };
    detach_controller(&w);
}

unsafe fn detach_controller(w: &Window) {
    if w.composition_drop_busy.get() {
        w.composition_drop_detach.set(true);
        composition_drop::revoke(w);
        return;
    }
    let input = w.composition_input.take();
    let _operation = input.as_ref().map(|_| composition::Operation::begin());
    drop(w.composition_drop.take());
    drop(w.requests.take());
    if let Some(input) = input {
        input.detach();
    }
    let controller = w.controller.take();
    if let (Some(web), Some(c)) = (w.web.take(), &controller) {
        w.handlers.get().detach(&web, c);
    }
    drop(w.composition.take());
    if w.composition_busy.get() {
        w.composition_deferred_close.replace(controller);
    } else if let Some(c) = controller {
        let _ = c.Close();
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_bounds(id: i32, moved: i32, width: i32, height: i32) {
    let Some(w) = window(id) else { return };
    w.bounds.set(RECT {
        right: width,
        bottom: height,
        ..Default::default()
    });
    if let Some(c) = w.controller() {
        let changed = if moved != 0 {
            c.NotifyParentWindowPositionChanged()
        } else {
            c.SetBounds(w.bounds.get())
        };
        if changed.is_ok() {
            let _ = composition::with_surface(&w, |surface| surface.resize(w.bounds.get()));
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_prepare_alpha_mask(id: i32, png: *const u8, len: usize) -> i32 {
    if id <= 0
        || png.is_null()
        || !(1..=composition::MAX_PNG_BYTES).contains(&len)
        || window(id).is_some()
    {
        return 0;
    }
    PREPARED_ALPHA_MASKS.with_borrow_mut(|masks| {
        let std::collections::btree_map::Entry::Vacant(slot) = masks.entry(id) else {
            return 0;
        };
        slot.insert(std::slice::from_raw_parts(png, len).to_vec());
        1
    })
}

#[no_mangle]
pub extern "C" fn sp_webview_cancel_alpha_mask(id: i32) {
    PREPARED_ALPHA_MASKS.with_borrow_mut(|masks| masks.remove(&id));
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_composition_cursor(id: i32) -> i32 {
    let input = window(id).and_then(|window| window.composition_input.borrow().clone());
    input.is_some_and(|input| input.set_cursor()) as i32
}

#[no_mangle]
pub extern "C" fn sp_webview_composition_shutdown() {
    if WINDOWS.with_borrow(BTreeMap::is_empty) {
        PREPARED_ALPHA_MASKS.with_borrow_mut(BTreeMap::clear);
        composition::shutdown();
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_inspect(id: i32, out: *mut sp_window_info) -> i32 {
    let (Some(w), Some(out)) = (window(id), out.as_mut()) else {
        return 0;
    };
    let mut zoom = 1.0;
    let (mut back, mut forward) = (BOOL::default(), BOOL::default());
    if let Some(c) = w.controller() {
        let _ = c.ZoomFactor(&mut zoom);
    }
    if let Some(web) = w.web() {
        let _ = web.CanGoBack(&mut back);
        let _ = web.CanGoForward(&mut forward);
    }
    *out = sp_window_info {
        zoom: (zoom * 100.0 + 0.5) as i32,
        can_back: back.0,
        can_forward: forward.0,
        ..Default::default()
    };
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_set_background_color(
    id: i32,
    red: u8,
    green: u8,
    blue: u8,
    alpha: u8,
) -> i32 {
    let Some(w) = window(id) else { return 0 };
    let Some(controller) = w.controller() else { return 0 };
    let color = COREWEBVIEW2_COLOR {
        R: red,
        G: green,
        B: blue,
        A: if alpha == 0 { 0 } else { 255 },
    };
    controller
        .cast::<ICoreWebView2Controller2>()
        .and_then(|c| {
            c.SetDefaultBackgroundColor(color)?;
            let mut actual = COREWEBVIEW2_COLOR::default();
            c.DefaultBackgroundColor(&mut actual)?;
            Ok(actual.R == color.R && actual.G == color.G && actual.B == color.B && actual.A == color.A)
        })
        .is_ok_and(|matches| matches) as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_control(
    id: i32,
    command: i32,
    a: i32,
    _: i32,
    text: *const c_char,
) -> i32 {
    let Some(w) = window(id) else { return 0 };
    if command == SP_ZOOM {
        return w
            .controller()
            .is_some_and(|c| c.SetZoomFactor(a as f64 / 100.0).is_ok()) as i32;
    }
    let Some(web) = w.web() else { return 0 };
    let result = match command {
        SP_NAVIGATE if !utf8(text).is_empty() => web.Navigate(&HSTRING::from(utf8(text))),
        SP_BACK => web.GoBack(),
        SP_FORWARD => web.GoForward(),
        SP_PRINT => web
            .cast::<ICoreWebView2_16>()
            .and_then(|v| v.ShowPrintUI(COREWEBVIEW2_PRINT_DIALOG_KIND_BROWSER)),
        _ => return 0,
    };
    result.is_ok() as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_extra(id: i32, kind: i32, a: i32, _: *const c_char) -> i32 {
    let Some(w) = window(id) else { return 0 };
    match kind {
        SP_DROPS => {
            let enable = a != 0;
            if enable && w.browser_file_drop.borrow().is_some() {
                return 0;
            }
            if enable != w.drops.get() {
                if let Some(c) = w.controller() {
                    if c.cast::<ICoreWebView2Controller4>()
                        .and_then(|c| c.SetAllowExternalDrop(!enable))
                        .is_err()
                    {
                        return 0;
                    }
                }
                w.drops.set(enable);
            }
            1
        }
        SP_DEVTOOLS if a != 0 => w.web().is_some_and(|web| web.OpenDevToolsWindow().is_ok()) as i32,
        SP_CLEAR_DATA if (1..=3).contains(&a) => {
            let Some(web) = w.web() else { return 0 };
            let mut kinds = COREWEBVIEW2_BROWSING_DATA_KINDS(0);
            if a & 1 != 0 {
                kinds.0 |= COREWEBVIEW2_BROWSING_DATA_KINDS_DISK_CACHE.0;
            }
            if a & 2 != 0 {
                kinds.0 |= COREWEBVIEW2_BROWSING_DATA_KINDS_COOKIES.0;
            }
            web.cast::<ICoreWebView2_13>()
                .and_then(|w| w.Profile())
                .and_then(|p| p.cast::<ICoreWebView2Profile2>())
                .and_then(|p| {
                    p.ClearBrowsingData(
                        kinds,
                        &wv::ClearBrowsingDataCompletedHandler::create(Box::new(|_| Ok(()))),
                    )
                })
                .is_ok() as i32
        }
        _ => 0,
    }
}

#[no_mangle]
pub extern "C" fn sp_webview_browser_file_drop(id: i32, callback: Option<file_drop::Callback>) -> i32 {
    let Some(w) = window(id) else { return 0 };
    if w.composition_enabled || (callback.is_some() && (w.drops.get() || w.disable_javascript)) {
        return 0;
    }
    w.browser_file_drop.replace(callback.map(Rc::new));
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_composition_browser_file_drop(
    id: i32,
    callback: Option<file_drop::Callback>,
) -> i32 {
    let Some(w) = window(id) else { return 0 };
    if !w.composition_enabled || (callback.is_some() && (w.drops.get() || w.disable_javascript)) {
        return 0;
    }
    if let Some(callback) = callback {
        let previous = w.browser_file_drop.replace(Some(Rc::new(callback)));
        if let Some(base) = w.controller() {
            if composition_drop::enable(&w, &base).is_err() {
                w.browser_file_drop.replace(previous);
                return 0;
            }
        }
    } else {
        w.browser_file_drop.take();
        composition_drop::cancel(&w);
        if !w.composition_drop_busy.get() {
            drop(w.composition_drop.take());
        }
    }
    1
}

// Optional readback of the live Settings9 value on the owning STA.
#[no_mangle]
pub unsafe extern "C" fn sp_webview_non_client_regions(id: i32) -> i32 {
    let Some(web) = window(id).and_then(|w| w.web()) else { return -1 };
    let mut enabled = BOOL::default();
    web.Settings()
        .and_then(|s| s.cast::<ICoreWebView2Settings9>())
        .and_then(|s| s.IsNonClientRegionSupportEnabled(&mut enabled))
        .map_or(-1, |_| enabled.as_bool() as i32)
}

// Optional ABI 19 extension. The callback reports WebView2 completion, not submission.
#[no_mangle]
pub unsafe extern "C" fn sp_webview_clear_all(
    id: i32,
    ticket: i64,
    callback: Option<unsafe extern "C" fn(i64, i32)>,
) -> i32 {
    let Some(callback) = callback else { return 0 };
    let Some(web) = window(id).and_then(|w| w.web()) else { return 0 };
    web.cast::<ICoreWebView2_13>()
        .and_then(|w| w.Profile())
        .and_then(|p| p.cast::<ICoreWebView2Profile2>())
        .and_then(|p| {
            p.ClearBrowsingDataAll(&wv::ClearBrowsingDataCompletedHandler::create(Box::new(
                move |result| {
                    callback(ticket, result.err().map_or(0, |error| error.code().0));
                    Ok(())
                },
            )))
        })
        .is_ok() as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_send(id: i32, m: *const c_char) {
    if let Some(web) = window(id).and_then(|w| w.web()) {
        let _ = web.PostWebMessageAsString(&HSTRING::from(utf8(m)));
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_reload(id: i32) {
    if let Some(web) = window(id).and_then(|w| w.web()) {
        let _ = web.Reload();
    }
}

const ATTACH_SSO: i32 = 1 << 0;
const ATTACH_DISABLE_GENERAL_AUTOFILL: i32 = 1 << 1;
const ATTACH_FLUENT_OVERLAY_SCROLLBARS: i32 = 1 << 2;
const ATTACH_DISABLE_JAVASCRIPT: i32 = 1 << 3;
const ATTACH_IN_PRIVATE: i32 = 1 << 4;
const ATTACH_DISABLE_DOWNLOADS: i32 = 1 << 5;
const ATTACH_DISABLE_ZOOM_CONTROLS: i32 = 1 << 6;
const ATTACH_DISABLE_BROWSER_ACCELERATOR_KEYS: i32 = 1 << 7;
const ATTACH_UNIQUE_PRIVATE_PROFILE: i32 = 1 << 8;
const ATTACH_DISABLE_SWIPE_NAVIGATION: i32 = 1 << 9;
const ATTACH_ENABLE_SWIPE_NAVIGATION: i32 = 1 << 10;
const ATTACH_DISABLE_PASSWORD_AUTOSAVE: i32 = 1 << 11;
const ATTACH_ENABLE_PASSWORD_AUTOSAVE: i32 = 1 << 12;
const ATTACH_DISABLE_NON_CLIENT_REGIONS: i32 = 1 << 13;
const ATTACH_ENABLE_NON_CLIENT_REGIONS: i32 = 1 << 14;
const ATTACH_COMPOSITION: i32 = 1 << 15;
const ATTACH_SWIPE_NAVIGATION: i32 = ATTACH_DISABLE_SWIPE_NAVIGATION | ATTACH_ENABLE_SWIPE_NAVIGATION;
const ATTACH_PASSWORD_AUTOSAVE: i32 = ATTACH_DISABLE_PASSWORD_AUTOSAVE | ATTACH_ENABLE_PASSWORD_AUTOSAVE;
const ATTACH_NON_CLIENT_REGIONS: i32 = ATTACH_DISABLE_NON_CLIENT_REGIONS | ATTACH_ENABLE_NON_CLIENT_REGIONS;
const ATTACH_KNOWN_FLAGS: i32 = ATTACH_SSO
    | ATTACH_DISABLE_GENERAL_AUTOFILL
    | ATTACH_FLUENT_OVERLAY_SCROLLBARS
    | ATTACH_DISABLE_JAVASCRIPT
    | ATTACH_IN_PRIVATE
    | ATTACH_DISABLE_DOWNLOADS
    | ATTACH_DISABLE_ZOOM_CONTROLS
    | ATTACH_DISABLE_BROWSER_ACCELERATOR_KEYS
    | ATTACH_UNIQUE_PRIVATE_PROFILE
    | ATTACH_SWIPE_NAVIGATION
    | ATTACH_PASSWORD_AUTOSAVE
    | ATTACH_NON_CLIENT_REGIONS
    | ATTACH_COMPOSITION;

fn valid_attach_flags(flags: i32) -> bool {
    let incompatible = ATTACH_SSO | ATTACH_IN_PRIVATE;
    let composition_non_client = ATTACH_COMPOSITION | ATTACH_ENABLE_NON_CLIENT_REGIONS;
    flags & !ATTACH_KNOWN_FLAGS == 0
        && flags & incompatible != incompatible
        && flags & composition_non_client != composition_non_client
        && flags & ATTACH_SWIPE_NAVIGATION != ATTACH_SWIPE_NAVIGATION
        && flags & ATTACH_PASSWORD_AUTOSAVE != ATTACH_PASSWORD_AUTOSAVE
        && flags & ATTACH_NON_CLIENT_REGIONS != ATTACH_NON_CLIENT_REGIONS
        && (flags & ATTACH_UNIQUE_PRIVATE_PROFILE == 0 || flags & ATTACH_IN_PRIVATE != 0)
}

#[test]
fn private_webview_options_exclude_primary_account_sso() {
    assert!(valid_attach_flags(0));
    assert!(valid_attach_flags(ATTACH_SSO));
    assert!(valid_attach_flags(ATTACH_KNOWN_FLAGS
        & !(ATTACH_SSO | ATTACH_ENABLE_SWIPE_NAVIGATION | ATTACH_ENABLE_PASSWORD_AUTOSAVE | ATTACH_ENABLE_NON_CLIENT_REGIONS)));
    assert!(!valid_attach_flags(ATTACH_SSO | ATTACH_IN_PRIVATE));
    assert!(valid_attach_flags(1 << 5));
    assert!(valid_attach_flags(ATTACH_SSO | ATTACH_DISABLE_DOWNLOADS));
    assert!(valid_attach_flags(1 << 6));
    assert!(valid_attach_flags(
        ATTACH_IN_PRIVATE | ATTACH_DISABLE_BROWSER_ACCELERATOR_KEYS
    ));
    assert!(valid_attach_flags(
        ATTACH_IN_PRIVATE | ATTACH_UNIQUE_PRIVATE_PROFILE
    ));
    assert!(!valid_attach_flags(ATTACH_UNIQUE_PRIVATE_PROFILE));
    assert!(valid_attach_flags(ATTACH_IN_PRIVATE | ATTACH_COMPOSITION));
    assert!(valid_attach_flags(ATTACH_COMPOSITION | ATTACH_DISABLE_NON_CLIENT_REGIONS));
    assert!(!valid_attach_flags(ATTACH_COMPOSITION | ATTACH_ENABLE_NON_CLIENT_REGIONS));
    assert!(!valid_attach_flags(ATTACH_IN_PRIVATE | (1 << 16)));
    assert!(valid_attach_flags(ATTACH_DISABLE_SWIPE_NAVIGATION | ATTACH_ENABLE_PASSWORD_AUTOSAVE));
    assert!(!valid_attach_flags(ATTACH_SWIPE_NAVIGATION));
    assert!(!valid_attach_flags(ATTACH_PASSWORD_AUTOSAVE));
    assert!(valid_attach_flags(ATTACH_ENABLE_NON_CLIENT_REGIONS));
    assert!(valid_attach_flags(ATTACH_DISABLE_NON_CLIENT_REGIONS));
    assert!(!valid_attach_flags(ATTACH_NON_CLIENT_REGIONS));
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_attach(
    id: i32,
    parent: usize,
    url: PCWSTR,
    script: PCWSTR,
    transparent: i32,
    borderless: i32,
    folder: PCWSTR,
    width: i32,
    height: i32,
) -> i32 {
    attach(
        id,
        parent,
        url,
        script,
        transparent,
        borderless,
        folder,
        width,
        height,
        PCWSTR::null(),
        0,
        HSTRING::new(),
    )
}
#[no_mangle]
pub unsafe extern "C" fn sp_webview_attach_with_runtime(
    id: i32,
    parent: usize,
    url: PCWSTR,
    script: PCWSTR,
    transparent: i32,
    borderless: i32,
    folder: PCWSTR,
    width: i32,
    height: i32,
    runtime: PCWSTR,
) -> i32 {
    if runtime.is_null() {
        return 0;
    }
    attach(
        id,
        parent,
        url,
        script,
        transparent,
        borderless,
        folder,
        width,
        height,
        runtime,
        0,
        HSTRING::new(),
    )
}
#[no_mangle]
pub unsafe extern "C" fn sp_webview_attach_with_sso(
    id: i32,
    parent: usize,
    url: PCWSTR,
    script: PCWSTR,
    transparent: i32,
    borderless: i32,
    folder: PCWSTR,
    width: i32,
    height: i32,
    runtime: PCWSTR,
) -> i32 {
    attach(
        id,
        parent,
        url,
        script,
        transparent,
        borderless,
        folder,
        width,
        height,
        runtime,
        ATTACH_SSO,
        HSTRING::new(),
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_attach_without_autofill(
    id: i32,
    parent: usize,
    url: PCWSTR,
    script: PCWSTR,
    transparent: i32,
    borderless: i32,
    folder: PCWSTR,
    width: i32,
    height: i32,
    runtime: PCWSTR,
    sso: i32,
) -> i32 {
    let sso = match sso {
        0 => 0,
        1 => ATTACH_SSO,
        _ => return 0,
    };
    attach(
        id,
        parent,
        url,
        script,
        transparent,
        borderless,
        folder,
        width,
        height,
        runtime,
        sso | ATTACH_DISABLE_GENERAL_AUTOFILL,
        HSTRING::new(),
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_attach_with_options(
    id: i32,
    parent: usize,
    url: PCWSTR,
    script: PCWSTR,
    transparent: i32,
    borderless: i32,
    folder: PCWSTR,
    width: i32,
    height: i32,
    runtime: PCWSTR,
    flags: i32,
) -> i32 {
    attach(
        id,
        parent,
        url,
        script,
        transparent,
        borderless,
        folder,
        width,
        height,
        runtime,
        flags,
        HSTRING::new(),
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_attach_with_user_agent(
    id: i32,
    parent: usize,
    url: PCWSTR,
    script: PCWSTR,
    transparent: i32,
    borderless: i32,
    folder: PCWSTR,
    width: i32,
    height: i32,
    runtime: PCWSTR,
    flags: i32,
    user_agent: PCWSTR,
) -> i32 {
    if user_agent.is_null() {
        return 0;
    }
    let user_agent = user_agent.as_wide();
    if !(1..=1024).contains(&user_agent.len())
        || user_agent.first() == Some(&0x20)
        || user_agent.last() == Some(&0x20)
        || !user_agent.iter().all(|unit| (0x20..=0x7e).contains(unit))
    {
        return 0;
    }
    attach(
        id,
        parent,
        url,
        script,
        transparent,
        borderless,
        folder,
        width,
        height,
        runtime,
        flags,
        HSTRING::from_wide(user_agent),
    )
}

#[allow(clippy::too_many_arguments)]
unsafe fn attach(
    id: i32,
    parent: usize,
    url: PCWSTR,
    script: PCWSTR,
    transparent: i32,
    borderless: i32,
    folder: PCWSTR,
    width: i32,
    height: i32,
    runtime: PCWSTR,
    flags: i32,
    user_agent: HSTRING,
) -> i32 {
    let fixed = !runtime.is_null();
    if !valid_attach_flags(flags)
        || id <= 0
        || parent == 0
        || url.is_null()
        || script.is_null()
        || folder.is_null()
        || folder.is_empty()
        || (fixed && runtime.is_empty())
        || window(id).is_some()
    {
        return 0;
    }
    let composition = flags & ATTACH_COMPOSITION != 0;
    let initial_mask = composition
        .then(|| PREPARED_ALPHA_MASKS.with_borrow_mut(|masks| masks.remove(&id)))
        .flatten();
    let sso = flags & ATTACH_SSO != 0;
    let private_profile = if flags & ATTACH_UNIQUE_PRIVATE_PROFILE != 0 {
        let Ok(id) = GUID::new() else {
            return 0;
        };
        Some(HSTRING::from(format!(
            "sharpite-private-{:032x}",
            id.to_u128()
        )))
    } else {
        None
    };
    let fluent_scrollbars = flags & ATTACH_FLUENT_OVERLAY_SCROLLBARS != 0;
    let options: Option<ICoreWebView2EnvironmentOptions> = (sso || fluent_scrollbars).then(|| {
        let opt = wv::CoreWebView2EnvironmentOptions::default();
        opt.set_target_compatible_browser_version(env!("WEBVIEW2_TARGET_VERSION").into());
        if sso {
            opt.set_allow_single_sign_on_using_os_primary_account(true);
        }
        if fluent_scrollbars {
            opt.set_scroll_bar_style(COREWEBVIEW2_SCROLLBAR_STYLE_FLUENT_OVERLAY);
        }
        opt.into()
    });
    let w = Rc::new(Window {
        id,
        hwnd: HWND(parent as _),
        composition_enabled: composition,
        url: HSTRING::from_wide(url.as_wide()),
        script: HSTRING::from_wide(script.as_wide()),
        user_agent,
        transparent: transparent != 0,
        borderless: borderless != 0,
        disable_general_autofill: flags & ATTACH_DISABLE_GENERAL_AUTOFILL != 0,
        disable_javascript: flags & ATTACH_DISABLE_JAVASCRIPT != 0,
        in_private: flags & ATTACH_IN_PRIVATE != 0,
        private_profile,
        disable_downloads: flags & ATTACH_DISABLE_DOWNLOADS != 0,
        download_policy: downloads::take(id),
        disable_zoom_controls: flags & ATTACH_DISABLE_ZOOM_CONTROLS != 0,
        disable_browser_accelerator_keys: flags & ATTACH_DISABLE_BROWSER_ACCELERATOR_KEYS != 0,
        swipe_navigation: (flags & ATTACH_SWIPE_NAVIGATION != 0)
            .then_some(flags & ATTACH_ENABLE_SWIPE_NAVIGATION != 0),
        password_autosave: (flags & ATTACH_PASSWORD_AUTOSAVE != 0)
            .then_some(flags & ATTACH_ENABLE_PASSWORD_AUTOSAVE != 0),
        non_client_regions: (flags & ATTACH_NON_CLIENT_REGIONS != 0)
            .then_some(flags & ATTACH_ENABLE_NON_CLIENT_REGIONS != 0),
        escape: transient_escape::take(id),
        bounds: Cell::new(RECT {
            right: width,
            bottom: height,
            ..Default::default()
        }),
        ..Default::default()
    });
    WINDOWS.with_borrow_mut(|m| m.insert(id, w.clone()));
    let handler =
        wv::CreateCoreWebView2EnvironmentCompletedHandler::create(Box::new(move |result, env| {
            if !w.active() {
                return Ok(());
            }
            let env = match (result, env) {
                (Ok(()), Some(env)) => env,
                (r, _) => {
                    w.init_error(
                        fixed,
                        "WebView2 environment failed",
                        r.err().map_or(E_UNEXPECTED, |e| e.code()),
                    );
                    return Ok(());
                }
            };
            if composition {
                if let Err(error) = create_composition_controller(&w, &env, fixed, initial_mask) {
                    w.init_error(
                        fixed,
                        "WebView2 composition controller creation failed",
                        error.code(),
                    );
                }
                return Ok(());
            }
            let target = w.clone();
            let keep = env.clone();
            let on_ready = wv::CreateCoreWebView2ControllerCompletedHandler::create(Box::new(
                move |result, controller| {
                    if !target.active() {
                        if let Some(c) = controller {
                            let _ = c.Close();
                        }
                        return Ok(());
                    }
                    match (result, controller) {
                        (Ok(()), Some(c)) => {
                            if let Err(message) = events::install(&target, &keep, c) {
                                target.error(message);
                            }
                        }
                        (r, _) => target.init_error(
                            fixed,
                            if target.in_private {
                                "WebView2 InPrivate controller failed"
                            } else {
                                "WebView2 controller failed"
                            },
                            r.err().map_or(E_UNEXPECTED, |e| e.code()),
                        ),
                    }
                    Ok(())
                },
            ));
            let creation = if w.in_private {
                env.cast::<ICoreWebView2Environment10>().and_then(|env| {
                    let options = private_controller_options(&w, &env)?;
                    env.CreateCoreWebView2ControllerWithOptions(w.hwnd, &options, &on_ready)
                })
            } else {
                env.CreateCoreWebView2Controller(w.hwnd, &on_ready)
            };
            if let Err(e) = creation {
                let message = if w.in_private {
                    "WebView2 InPrivate controller creation failed"
                } else {
                    "WebView2 controller creation failed"
                };
                w.init_error(fixed, message, e.code());
            }
            Ok(())
        }));
    if let Err(e) =
        CreateCoreWebView2EnvironmentWithOptions(runtime, folder, options.as_ref(), &handler)
    {
        WINDOWS.with_borrow_mut(|m| m.remove(&id));
        if fixed {
            emit(
                id,
                SP_ERROR,
                &initialization_error(true, "WebView2 environment creation failed", e.code()),
                "",
            );
        }
        return 0;
    }
    1
}

unsafe fn private_controller_options(
    window: &Window,
    env: &ICoreWebView2Environment10,
) -> Result<ICoreWebView2ControllerOptions> {
    let options = env.CreateCoreWebView2ControllerOptions()?;
    options.SetIsInPrivateModeEnabled(true)?;
    if let Some(name) = &window.private_profile {
        options.SetProfileName(name)?;
    }
    Ok(options)
}

unsafe fn create_composition_controller(
    w: &Rc<Window>,
    env: &ICoreWebView2Environment,
    fixed: bool,
    initial_mask: Option<Vec<u8>>,
) -> Result<()> {
    let target = w.clone();
    let keep = env.clone();
    let on_ready = wv::CreateCoreWebView2CompositionControllerCompletedHandler::create(Box::new(
        move |result, controller| {
            let controller = result
                .and_then(|()| controller.ok_or_else(|| E_UNEXPECTED.into()))
                .and_then(|composition| {
                    composition
                        .cast::<ICoreWebView2Controller>()
                        .map(|base| (composition, base))
                });
            match controller {
                Ok((composition, base)) if target.active() => {
                    let _operation = composition::Operation::begin();
                    if let Err(message) =
                        install_composition(&target, &keep, &composition, &base, initial_mask)
                    {
                        if target.controller().is_some() {
                            detach_controller(&target);
                        } else {
                            let _ = base.Close();
                        }
                        target.error(message);
                    }
                }
                Ok((_, base)) => {
                    let _ = base.Close();
                }
                Err(error) => target.init_error(
                    fixed,
                    "WebView2 composition controller failed",
                    error.code(),
                ),
            }
            Ok(())
        },
    ));
    if w.in_private {
        let env = env.cast::<ICoreWebView2Environment10>()?;
        let options = private_controller_options(w, &env)?;
        env.CreateCoreWebView2CompositionControllerWithOptions(w.hwnd, &options, &on_ready)
    } else {
        env.cast::<ICoreWebView2Environment3>()?
            .CreateCoreWebView2CompositionController(w.hwnd, &on_ready)
    }
}

unsafe fn install_composition(
    w: &Rc<Window>,
    env: &ICoreWebView2Environment,
    controller: &ICoreWebView2CompositionController,
    base: &ICoreWebView2Controller,
    initial_mask: Option<Vec<u8>>,
) -> std::result::Result<(), &'static str> {
    let mut surface = composition::Surface::new(w.hwnd, controller, w.bounds.get())
        .map_err(|_| "WebView2 composition surface initialization failed")?;
    if let Some(png) = initial_mask {
        surface
            .set_mask(&png)
            .map_err(|_| "WebView2 startup alpha mask failed")?;
    }
    if !w.active() {
        return Err("The WebView2 composition window closed during initialization");
    }
    let input = composition_input::Route::install(w.id, w.hwnd, controller, base)
        .map_err(|_| "WebView2 composition input initialization failed")?;
    if !w.active() {
        input.detach();
        return Err("The WebView2 composition window closed during initialization");
    }
    w.composition.replace(Some(surface));
    w.composition_input.replace(Some(input.clone()));
    w.controller.replace(Some(base.clone()));
    if w.browser_file_drop.borrow().is_some() {
        composition_drop::enable(w, base)
            .map_err(|_| "WebView2 composition browser file drop initialization failed")?;
    }
    events::install(w, env, base.clone())?;
    if w.active() {
        input.focus_if_current();
    }
    Ok(())
}
