//! CEF UI thread state. The reader thread posts commands and handles resource
//! replies separately, since the UI may be waiting for a response.
use crate::{
    assets, client,
    wayland::{self, Surface},
    wire::{self, Frame as Packet},
};
use cef::*;
use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Arc, Condvar, Mutex,
};

#[derive(Default)]
struct State {
    browsers: BTreeMap<i32, Browser>,
    surfaces: BTreeMap<i32, Surface>,
    profiles: BTreeMap<(bool, String), RequestContext>,
    opening: BTreeMap<i32, Vec<Packet>>,
    closing: BTreeSet<i32>,
}
thread_local! { static STATE:RefCell<State>=RefCell::new(State::default()); }
static STOPPING: AtomicBool = AtomicBool::new(false);
pub fn stopping() -> bool {
    STOPPING.load(Ordering::Acquire)
}
pub fn current(id: i32) -> Option<Browser> {
    STATE.with_borrow(|s| s.browsers.get(&id).cloned())
}
fn empty() -> bool {
    STATE.with_borrow(|s| s.browsers.is_empty() && s.opening.is_empty())
}
pub fn finish() -> bool {
    let orderly = stopping() && empty();
    STATE.with(|slot| drop(slot.take()));
    orderly
}

#[cfg(target_os = "linux")]
#[link(name = "X11")]
extern "C" {
    fn XQueryTree(
        display: *mut sys::XDisplay,
        window: u64,
        root: *mut u64,
        parent: *mut u64,
        children: *mut *mut u64,
        count: *mut u32,
    ) -> i32;
    fn XFree(p: *mut std::ffi::c_void) -> i32;
    fn XResizeWindow(display: *mut sys::XDisplay, window: u64, width: u32, height: u32) -> i32;
    fn XFlush(display: *mut sys::XDisplay) -> i32;
}

#[cfg(windows)]
use windows_sys::Win32::UI::WindowsAndMessaging::{
    DestroyWindow, GetParent, SetWindowPos, SWP_ASYNCWINDOWPOS, SWP_NOACTIVATE, SWP_NOZORDER,
};

fn attached(host: &BrowserHost, expected: usize) -> bool {
    #[cfg(windows)]
    unsafe {
        GetParent(host.window_handle().0.cast()) as usize == expected
    }
    #[cfg(target_os = "linux")]
    unsafe {
        if wayland::enabled() {
            return true;
        }
        let (mut root, mut parent, mut children, mut count) = (0, 0, std::ptr::null_mut(), 0);
        let display = sys::cef_get_xdisplay();
        if display.is_null() {
            return false;
        }
        let valid = XQueryTree(
            display,
            host.window_handle(),
            &mut root,
            &mut parent,
            &mut children,
            &mut count,
        );
        if !children.is_null() {
            XFree(children.cast());
        }
        valid != 0 && parent as usize == expected
    }
}

pub fn created(id: i32, parent: usize, browser: Browser) {
    let pending = STATE.with_borrow_mut(|s| {
        s.browsers.insert(id, browser.clone());
        s.opening.remove(&id).unwrap_or_default()
    });
    let Some(host) = browser.host() else {
        wire::signal(wire::FATAL, id, "Chromium returned no browser host.");
        return;
    };
    if !attached(&host, parent) {
        wire::signal(
            wire::FATAL,
            id,
            if cfg!(windows) {
                "Chromium could not attach to its Windows parent window."
            } else {
                "Chromium could not attach to its X11 parent window."
            },
        );
        return;
    }
    wire::signal(wire::OPEN, id, "sharpite-browser/9");
    if stopping() {
        host.close_browser(1);
        return;
    }
    for frame in pending {
        execute(frame);
    }
}

#[cfg(windows)]
wrap_task! {
    struct Detach {
        browser: Browser,
    }
    impl Task {
        fn execute(&self) {
            if self.browser.is_valid() != 0 {
                if let Some(host) = self.browser.host() {
                    unsafe {
                        DestroyWindow(host.window_handle().0.cast());
                    }
                }
            }
        }
    }
}

pub fn detach(id: i32, browser: Option<&mut Browser>) -> i32 {
    #[cfg(windows)]
    if stopping() || STATE.with_borrow(|s| s.closing.contains(&id)) {
        if let Some(b) = browser {
            return post_task(ThreadId::UI, Some(&mut Detach::new(b.clone())));
        }
    }
    #[cfg(target_os = "linux")]
    let _ = (id, browser);
    0
}

pub fn closed(id: i32) {
    let (_browser, surface) = STATE.with_borrow_mut(|s| {
        s.closing.remove(&id);
        (s.browsers.remove(&id), s.surfaces.remove(&id))
    });
    if let Some(surface) = surface {
        surface.stop();
    }
    if !stopping() {
        wire::signal(wire::CLOSE, id, "");
    } else if empty() {
        quit_message_loop();
    }
}

fn positive<T: std::str::FromStr>(s: &str) -> Option<T> {
    if !s.bytes().all(|b| b.is_ascii_digit()) || s.bytes().all(|b| b == b'0') {
        return None;
    }
    s.parse().ok()
}

fn profile(key: String, development: bool) -> Option<RequestContext> {
    if key == "." || key == ".." || key.contains(['/', '\\', ':', '\0']) {
        return None;
    }
    let name = (development, key);
    if let Some(profile) = STATE.with_borrow(|s| s.profiles.get(&name).cloned()) {
        return Some(profile);
    }
    let mut settings = RequestContextSettings::default();
    if !development && !name.1.is_empty() {
        let root = std::env::var("SHARPITE_CEF_CACHE").ok()?;
        settings.cache_path = CefString::from(format!("{root}/{}", name.1).as_str());
    }
    let ctx = request_context_create_context(Some(&settings), None)?;
    STATE.with_borrow_mut(|s| s.profiles.insert(name, ctx.clone()));
    Some(ctx)
}

fn create(frame: Packet) -> Option<()> {
    let id = frame.window;
    let without_javascript = frame.kind == wire::OPEN_WITHOUT_JAVASCRIPT;
    let report_title = frame.number & wire::OPEN_REPORT_DOCUMENT_TITLES != 0;
    if without_javascript && !frame.data.is_empty() {
        return None;
    }
    let val = parse_json(
        Some(&CefString::from(frame.text.as_str())),
        JsonParserOptions::RFC,
    )?;
    if val.get_type() != ValueType::DICTIONARY
        || STATE.with_borrow(|s| s.browsers.contains_key(&id) || s.opening.contains_key(&id))
    {
        return None;
    }
    let options = val.dictionary()?;
    let text =
        |key: &str| CefString::from(&options.string(Some(&CefString::from(key)))).to_string();
    let int = |key: &str| options.int(Some(&CefString::from(key)));
    let (width, height, scale) = (int("width"), int("height"), int("scale"));
    let parent: usize = positive(&text("parent"))?;
    let url = text("url");
    if id <= 0
        || options.get_type(Some(&CefString::from("remote"))) != ValueType::BOOL
        || options.get_type(Some(&CefString::from("profile"))) != ValueType::STRING
        || url.is_empty()
        || width <= 0
        || height <= 0
        || (wayland::enabled() && !wayland::valid_size(width, height, scale))
    {
        return None;
    }
    let bounds = Rect {
        x: 0,
        y: 0,
        width,
        height,
    };
    #[cfg(windows)]
    let handle = sys::HWND(parent as _);
    #[cfg(target_os = "linux")]
    let handle = parent as u64;
    let mut surface = None;
    let mut info = if wayland::enabled() {
        surface = Some(Surface::new(id, width, height, scale));
        WindowInfo::default().set_as_windowless(Default::default())
    } else {
        WindowInfo::default().set_as_child(handle, &bounds)
    };
    info.runtime_style = RuntimeStyle::ALLOY;
    let mut settings = BrowserSettings::default();
    let mut extra = if without_javascript {
        settings.javascript = cef::State::DISABLED;
        None
    } else {
        let extra = dictionary_value_create()?;
        let mut origins = options.list(Some(&CefString::from("origins")))?.copy()?;
        let bridge = std::str::from_utf8(&frame.data).ok()?;
        if extra.set_string(
            Some(&CefString::from("bridge")),
            Some(&CefString::from(bridge)),
        ) == 0
            || extra.set_list(Some(&CefString::from("origins")), Some(&mut origins)) == 0
        {
            return None;
        }
        Some(extra)
    };
    let development = options.bool(Some(&CefString::from("viteAssetMiddleware"))) != 0;
    let mut context = profile(text("profile"), development)?;
    let mut client = client::new(id, parent, &options, surface.clone(), report_title);
    STATE.with_borrow_mut(|s| {
        s.opening.insert(id, Vec::new());
        if let Some(surface) = surface {
            s.surfaces.insert(id, surface);
        }
    });
    if browser_host_create_browser(
        Some(&info),
        Some(&mut client),
        Some(&CefString::from(url.as_str())),
        Some(&settings),
        extra.as_mut(),
        Some(&mut context),
    ) == 0
    {
        STATE.with_borrow_mut(|s| {
            s.opening.remove(&id);
            s.surfaces.remove(&id);
        });
        wire::signal(wire::FAILED, id, "Could not create Chromium child window.");
    }
    Some(())
}

fn resize(id: i32, host: &BrowserHost, frame: &Packet) {
    let width = frame.number;
    let Some(height) = positive::<i32>(&frame.text).filter(|_| width > 0) else {
        wire::signal(wire::FATAL, id, "Invalid Chromium resize.");
        return;
    };
    #[cfg(windows)]
    unsafe {
        SetWindowPos(
            host.window_handle().0.cast(),
            std::ptr::null_mut(),
            0,
            0,
            width,
            height,
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS,
        );
    }
    #[cfg(target_os = "linux")]
    if wayland::enabled() {
        let Some(scale) = std::str::from_utf8(&frame.data)
            .ok()
            .and_then(positive::<i32>)
            .filter(|s| wayland::valid_size(width, height, *s))
        else {
            wire::signal(wire::FATAL, id, "Unsupported Wayland window size or scale.");
            return;
        };
        if let Some(surface) = STATE.with_borrow(|s| s.surfaces.get(&id).cloned()) {
            surface.resize(width, height, scale);
            host.notify_screen_info_changed();
            host.was_resized();
        }
        return;
    } else {
        unsafe {
            let d = sys::cef_get_xdisplay();
            if !d.is_null() {
                XResizeWindow(d, host.window_handle(), width as u32, height as u32);
                XFlush(d);
            }
        }
    }
    host.notify_move_or_resize_started();
}

wrap_client! { struct Inspector; impl Client {} }
wrap_completion_callback! { struct Cleared; impl CompletionCallback {fn on_complete(&self){} } }

fn execute(frame: Packet) {
    let id = frame.window;
    if matches!(frame.kind, wire::OPEN | wire::OPEN_WITHOUT_JAVASCRIPT) {
        if create(frame).is_none() {
            wire::signal(
                wire::FATAL,
                id,
                "Invalid Chromium configuration or unsupported window size.",
            );
        }
        return;
    }
    let Some(browser) = current(id) else {
        STATE.with_borrow_mut(|s| {
            if let Some(queue) = s.opening.get_mut(&id) {
                if frame.kind == wire::INPUT
                    && queue.len() >= 128
                    && (frame.text.starts_with("4 ")
                        || (frame.text.starts_with("1 ") && frame.text.ends_with(" 0 0")))
                {
                    return;
                }
                if frame.kind == wire::RESIZE
                    && queue.last().is_some_and(|p| p.kind == wire::RESIZE)
                {
                    queue.pop();
                }
                queue.push(frame);
            }
        });
        return;
    };
    let Some(host) = browser.host() else {
        return;
    };
    match frame.kind {
        wire::RESIZE => resize(id, &host, &frame),
        wire::INPUT => {
            if let Some(surface) = STATE.with_borrow(|s| s.surfaces.get(&id).cloned()) {
                surface.input(&host, &frame.text)
            }
        }
        wire::CLOSE => {
            #[cfg(windows)]
            {
                if host.is_ready_to_be_closed() != 0 {
                    unsafe {
                        DestroyWindow(host.window_handle().0.cast());
                    }
                    return;
                }
                STATE.with_borrow_mut(|s| s.closing.insert(id));
            }
            host.close_browser(1);
        }
        wire::SEND => {
            if let (Some(mut msg), Some(main)) = (
                process_message_create(Some(&CefString::from("sharpite.send"))),
                browser.main_frame(),
            ) {
                if let Some(args) = msg.argument_list() {
                    args.set_string(0, Some(&CefString::from(frame.text.as_str())));
                    main.send_process_message(ProcessId::RENDERER, Some(&mut msg));
                }
            }
        }
        wire::RELOAD => browser.reload_ignore_cache(),
        wire::NAVIGATE => {
            if let Some(main) = browser.main_frame() {
                main.load_url(Some(&CefString::from(frame.text.as_str())));
            }
        }
        wire::ZOOM if frame.number > 0 => {
            host.set_zoom_level((frame.number as f64 / 100.0).ln() / 1.2f64.ln())
        }
        wire::BACK => browser.go_back(),
        wire::FORWARD => browser.go_forward(),
        wire::PRINT => host.print(),
        wire::INSPECT => host.show_dev_tools(
            Some(&WindowInfo::default()),
            Some(&mut Inspector::new()),
            Some(&BrowserSettings::default()),
            Some(&Point::default()),
        ),
        wire::CLEAR => {
            if let Some(context) = host.request_context() {
                if frame.number & 1 != 0 {
                    context.clear_http_cache(Some(&mut Cleared::new()));
                }
                if frame.number & 2 != 0 {
                    if let Some(cookies) = context.cookie_manager(None) {
                        cookies.delete_cookies(
                            Some(&CefString::default()),
                            Some(&CefString::default()),
                            None,
                        );
                    }
                }
            }
        }
        _ => (),
    }
}

// Limit high-frequency input while CEF's UI thread is busy. Resource reads
// must continue to be delivered on CEF's IO thread.
static SLOTS: Mutex<u16> = Mutex::new(256);
static AVAILABLE: Condvar = Condvar::new();
fn release_slot() {
    *SLOTS.lock().unwrap() += 1;
    AVAILABLE.notify_one();
}
type Pending = Arc<Mutex<Option<Packet>>>;
wrap_task! {
    struct Command {
        packet: Pending,
    }
    impl Task {
        fn execute(&self) {
            let frame = self.packet.lock().unwrap().take();
            let Some(frame) = frame else { return };
            match frame.kind {
                wire::ASSET_BODY_READ => assets::complete_read(frame),
                0 => {
                    STOPPING.store(true, Ordering::Release);
                    if empty() {
                        quit_message_loop();
                        return;
                    }
                    let browsers =
                        STATE.with_borrow(|s| s.browsers.values().cloned().collect::<Vec<_>>());
                    for b in browsers {
                        if let Some(host) = b.host() {
                            host.close_browser(1);
                        }
                    }
                }
                _ => {
                    if frame.kind == wire::INPUT {
                        release_slot();
                    }
                    execute(frame);
                }
            }
        }
    }
}

fn post(frame: Packet) {
    let input = frame.kind == wire::INPUT;
    if input {
        let mut count = AVAILABLE
            .wait_while(SLOTS.lock().unwrap(), |n| *n == 0)
            .unwrap();
        *count -= 1;
    }
    let thread = if frame.kind == wire::ASSET_BODY_READ {
        ThreadId::IO
    } else {
        ThreadId::UI
    };
    let mut cmd = Command::new(Arc::new(Mutex::new(Some(frame))));
    if post_task(thread, Some(&mut cmd)) == 0 && input {
        release_slot();
    }
}

pub fn receive() {
    let mut input = std::io::stdin().lock();
    while let Ok(frame) = Packet::read(&mut input) {
        match frame.kind {
            wire::ASSET | wire::FILE_ASSET | wire::ASSET_MIDDLEWARE => assets::complete(frame),
            _ => post(frame),
        }
    }
    post(Packet::default())
}

#[cfg(test)]
#[test]
fn open_without_javascript_rejects_bridge_data() {
    execute(Packet {
        kind: wire::OPEN_WITHOUT_JAVASCRIPT,
        window: 12,
        data: b"window.bridge = true".to_vec(),
        ..Default::default()
    });
    wire::SENT.with_borrow_mut(|out| {
        let reply = out.pop().expect("invalid open must report a failure");
        assert_eq!((reply.kind, reply.window), (wire::FATAL, 12));
        assert!(out.is_empty());
    });
}
