//! Private native ABI slice for the GTK 4 loop and local app assets.
use crate::{
    abi::{
        sp_asset_fn, sp_event_fn, sp_upload_fn, sp_window_info, SP_BACK, SP_CLOSED, SP_CLOSING,
        SP_COMMITTED, SP_DECORATIONS, SP_DECORATIONS_QUERY, SP_FORWARD, SP_FULLSCREEN, SP_MESSAGE,
        SP_NAVIGATE, SP_NAVIGATING, SP_OWNER, SP_PERMISSION, SP_READY, SP_RESIZABLE, SP_SIZE,
        SP_TITLE, SP_WAKE, SP_ZOOM,
    },
    app_icon::{self, Texture},
    assets,
    cursor_appearance::Appearance,
    event_loop::{Dispatcher, EventLoop},
    gtk::*,
    ipc::Channel,
    permission,
    webview::{valid_profile_key, Context, HistoryDirection, Session, View},
    window::Window,
};
use std::{
    cell::{Cell, RefCell},
    collections::BTreeMap,
    ffi::{c_char, c_void, CStr, CString, OsStr},
    ptr::null,
    rc::{Rc, Weak},
    sync::{Mutex, OnceLock},
    thread::{self, ThreadId},
};

struct NativeWindow {
    ipc: Option<Channel>,
    media_policy: Option<permission::Connection>,
    window: Window,
    view: View,
    load_handler: std::ffi::c_ulong,
    policy_handler: std::ffi::c_ulong,
    cursor_handler: std::ffi::c_ulong,
    start_uri: CString,
    started: Cell<bool>,
    close_phase: Cell<ClosePhase>,
    icon: RefCell<Option<Rc<Texture>>>,
    applied_icon: Cell<bool>,
    cursor: Appearance,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum ClosePhase {
    Open,
    Deciding,
    Accepted,
}

impl Drop for NativeWindow {
    fn drop(&mut self) {
        unsafe {
            g_signal_handler_disconnect(self.view.as_ptr().cast(), self.load_handler);
            g_signal_handler_disconnect(self.view.as_ptr().cast(), self.policy_handler);
            g_signal_handler_disconnect(self.view.as_ptr().cast(), self.cursor_handler);
        }
    }
}

impl NativeWindow {
    fn is_closing(&self) -> bool {
        self.close_phase.get() != ClosePhase::Open
    }

    fn accepts_controls(&self) -> bool {
        self.close_phase.get() != ClosePhase::Accepted
    }

    fn is_local(&self) -> bool {
        self.start_uri.as_c_str() != c"about:blank"
    }

    fn permits_navigation(&self, uri: &CStr) -> bool {
        if self.is_local() {
            let bytes = uri.to_bytes();
            bytes.len() <= 65536
                && !bytes
                    .iter()
                    .any(|byte| byte.is_ascii_control() || *byte == b'\\')
                && assets::allowed(uri)
        } else {
            uri == c"about:blank"
        }
    }

    fn has_history(&self, direction: HistoryDirection) -> bool {
        self.view
            .history_uri(direction)
            .is_some_and(|uri| self.permits_navigation(uri))
    }

    fn go(&self, direction: HistoryDirection) -> bool {
        if self.is_closing() || !self.has_history(direction) {
            return false;
        }
        self.invalidate_media_request();
        self.view.go(direction);
        true
    }

    fn invalidate_media_request(&self) {
        if let Some(policy) = &self.media_policy {
            policy.invalidate();
        }
    }
}

struct Host {
    event: sp_event_fn,
    asset: sp_asset_fn,
    windows: BTreeMap<i32, Rc<NativeWindow>>,
    context: Context,
    profile: Session,
    named_profiles: BTreeMap<CString, Session>,
    event_loop: Rc<EventLoop>,
    running: bool,
    icon_backend: Option<app_icon::Backend>,
    startup_icon: Option<Rc<Texture>>,
    runtime_icon: Option<Rc<Texture>>,
}

impl Host {
    fn app_icon(&self) -> Option<Rc<Texture>> {
        self.runtime_icon
            .as_ref()
            .or(self.startup_icon.as_ref())
            .cloned()
    }
}

struct Control {
    dispatch: Dispatcher,
    quitting: bool,
}

thread_local! {
    static HOST: RefCell<Option<Host>> = const { RefCell::new(None) };
}
static CONTROL: Mutex<Option<Control>> = Mutex::new(None);
static GTK_THREAD: OnceLock<ThreadId> = OnceLock::new();

fn emit(id: i32, kind: i32, value: *const c_char) -> i32 {
    emit_with_source(id, kind, value, null())
}

fn emit_with_source(id: i32, kind: i32, value: *const c_char, source: *const c_char) -> i32 {
    let callback = HOST.with_borrow(|host| host.as_ref().and_then(|host| host.event));
    callback.map_or(0, |callback| unsafe { callback(id, kind, value, source) })
}

fn find_window(id: i32) -> Option<Rc<NativeWindow>> {
    HOST.with_borrow(|host| host.as_ref()?.windows.get(&id).cloned())
}

fn shutting_down() -> bool {
    CONTROL
        .lock()
        .unwrap()
        .as_ref()
        .is_none_or(|control| control.quitting)
}

/// # Safety
/// The request must belong to a live WebKit view on this GTK thread.
pub(super) unsafe fn media_permission(id: i32, view: *mut WebKitWebView, kind: &CStr) -> i32 {
    let Some(window) = find_window(id) else {
        return 2;
    };
    let Some(policy) = &window.media_policy else {
        return 2;
    };
    let Some(channel) = &window.ipc else { return 2 };
    if window.view.as_ptr() != view || window.is_closing() || shutting_down() {
        return 2;
    }
    let uri = webkit_web_view_get_uri(view);
    if uri.is_null() || !window.permits_navigation(CStr::from_ptr(uri)) {
        return 2;
    }
    // WebKit exposes the media flags but no requesting frame. This channel
    // exists only for our packaged pages, whose asset CSP disallows frames.
    let source = CStr::from_ptr(uri).to_owned();
    let Some(document) = channel.document_token(&source) else {
        return 2;
    };
    let revision = policy.revision();
    let decision = emit_with_source(id, SP_PERMISSION, kind.as_ptr(), source.as_ptr());

    let current = webkit_web_view_get_uri(view);
    if shutting_down()
        || window.is_closing()
        || !find_window(id).is_some_and(|active| Rc::ptr_eq(&active, &window))
        || current.is_null()
        || CStr::from_ptr(current) != source.as_c_str()
        || channel.document_token(&source).as_ref() != Some(&document)
    {
        return 2;
    }
    policy.resolve(revision, decision)
}

pub(super) struct DialogParent(Weak<NativeWindow>);

impl DialogParent {
    pub(super) fn with_window<T>(&self, action: impl FnOnce(&Window) -> T) -> Option<T> {
        if CONTROL
            .lock()
            .unwrap()
            .as_ref()
            .is_none_or(|control| control.quitting)
        {
            return None;
        }
        let parent = self
            .0
            .upgrade()
            .filter(|parent| parent.accepts_controls())?;
        Some(action(&parent.window))
    }
}

pub(super) fn dialog_parent(id: i32) -> Option<DialogParent> {
    find_window(id).map(|window| DialogParent(Rc::downgrade(&window)))
}

unsafe extern "C" fn cursor_changed(view: *mut GtkWidget, _: *mut GParamSpec, data: gpointer) {
    if let Some(window) = find_window(data as isize as i32) {
        if window.view.as_ptr().cast::<GtkWidget>() == view && window.accepts_controls() {
            // SAFETY: The UI registry's Rc keeps the matching signal-emitting view alive.
            unsafe { window.cursor.refresh(view) };
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_set_cursor_icon(id: i32, name: *const c_char) -> i32 {
    let Some(window) = find_window(id).filter(|window| window.accepts_controls()) else {
        return 0;
    };
    let name = (!name.is_null()).then(|| CStr::from_ptr(name));
    // SAFETY: The UI registry lookup returns an Rc that keeps the view alive for this call.
    unsafe { window.cursor.set_icon(window.view.as_ptr().cast(), name) }.into()
}

#[no_mangle]
pub extern "C" fn sp_window_set_cursor_visible(id: i32, visible: i32) -> i32 {
    let Some(window) = find_window(id).filter(|window| window.accepts_controls()) else {
        return 0;
    };
    // SAFETY: The UI registry lookup returns an Rc that keeps the view alive for this call.
    unsafe {
        window
            .cursor
            .set_visible(window.view.as_ptr().cast(), visible)
    }
    .into()
}

pub(super) fn has_ui_host() -> bool {
    HOST.with_borrow(Option::is_some)
}

pub(super) fn asset_owner(view: *mut WebKitWebView) -> Option<(i32, sp_asset_fn)> {
    HOST.with_borrow(|host| {
        let host = host.as_ref()?;
        host.windows.iter().find_map(|(&id, window)| {
            if window.view.as_ptr() == view
                && window.is_local()
                && window.started.get()
                && !window.is_closing()
            {
                Some((id, host.asset))
            } else {
                None
            }
        })
    })
}

#[no_mangle]
pub unsafe extern "C" fn sp_init(
    events: sp_event_fn,
    asset: sp_asset_fn,
    uploads: sp_upload_fn,
) -> i32 {
    let mut control = CONTROL.lock().unwrap();
    let thread = thread::current().id();
    if control.is_some()
        || GTK_THREAD.get().is_some_and(|owner| *owner != thread)
        || events.is_none()
        || asset.is_none()
        || uploads.is_none()
        || gtk_init_check() == 0
    {
        return 0;
    }
    GTK_THREAD.get_or_init(|| thread);
    let (Ok(context), Ok(profile), Ok(event_loop)) =
        (Context::new(), Session::default_profile(), EventLoop::new())
    else {
        return 0;
    };
    assets::register(context.as_ptr());
    if std::env::var_os("SHARPITE_TRACE").as_deref() == Some(OsStr::new("1")) {
        let display = gdk_display_get_default();
        if !display.is_null() {
            eprintln!(
                "Sharpite GTK 4 display: {}",
                CStr::from_ptr(g_type_name_from_instance(display.cast())).to_string_lossy()
            );
        }
    }
    let dispatch = event_loop.dispatcher();
    HOST.set(Some(Host {
        event: events,
        asset,
        windows: BTreeMap::new(),
        context,
        profile,
        named_profiles: BTreeMap::new(),
        event_loop: Rc::new(event_loop),
        running: false,
        icon_backend: app_icon::backend(gdk_display_get_default()),
        startup_icon: None,
        runtime_icon: None,
    }));
    *control = Some(Control {
        dispatch,
        quitting: false,
    });
    1
}

#[no_mangle]
pub extern "C" fn sp_supports_upload() -> i32 {
    0
}

#[no_mangle]
pub unsafe extern "C" fn sp_app_icon(_: *const c_char, image: *const c_void, length: i32) {
    if image.is_null() || length <= 0 {
        return;
    }
    if let Some(texture) =
        Texture::from_png(std::slice::from_raw_parts(image.cast(), length as usize))
    {
        replace_app_icon(Some(Rc::new(texture)), false);
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_app_icon_file(path: *const c_char) -> i32 {
    if path.is_null() {
        return 0;
    }
    let Some(texture) = Texture::from_file(CStr::from_ptr(path)) else {
        return 0;
    };
    replace_app_icon(Some(Rc::new(texture)), false) as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_runtime_app_icon_file(path: *const c_char) -> i32 {
    if !has_native_icons() {
        return 0;
    }
    let icon = if path.is_null() {
        None
    } else {
        let Some(texture) = Texture::from_file(CStr::from_ptr(path)) else {
            return 0;
        };
        Some(Rc::new(texture))
    };
    replace_app_icon(icon, true) as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_icon_file(id: i32, path: *const c_char) -> i32 {
    if !has_native_icons() {
        return 0;
    }
    let Some(window) = find_window(id).filter(|window| window.accepts_controls()) else {
        return 0;
    };
    let icon = if path.is_null() {
        None
    } else {
        let Some(texture) = Texture::from_file(CStr::from_ptr(path)) else {
            return 0;
        };
        Some(Rc::new(texture))
    };
    window.icon.replace(icon);
    apply_current_icon(id, &window);
    find_window(id).is_some_and(|active| Rc::ptr_eq(&active, &window)) as i32
}

fn has_native_icons() -> bool {
    HOST.with_borrow(|host| {
        host.as_ref()
            .is_some_and(|host| host.icon_backend.is_some())
    })
}

fn replace_app_icon(icon: Option<Rc<Texture>>, runtime: bool) -> bool {
    let windows = HOST.with_borrow_mut(|host| {
        let host = host.as_mut()?;
        if runtime {
            host.runtime_icon = icon;
        } else {
            host.startup_icon = icon;
        }
        Some(
            host.windows
                .iter()
                .map(|(&id, window)| (id, Rc::clone(window)))
                .collect::<Vec<_>>(),
        )
    });
    let Some(windows) = windows else { return false };
    for (id, window) in windows {
        if window.icon.borrow().is_none() {
            apply_current_icon(id, &window);
        }
    }
    true
}

fn apply_current_icon(id: i32, window: &Rc<NativeWindow>) {
    let icon = HOST.with_borrow(|host| {
        let host = host.as_ref()?;
        let active = host.windows.get(&id)?;
        if !Rc::ptr_eq(active, window) || !window.accepts_controls() {
            return None;
        }
        Some((
            host.icon_backend?,
            window.icon.borrow().clone().or_else(|| host.app_icon()),
        ))
    });
    if let Some((backend, icon)) = icon {
        // A native notification can cause a nested update or close.
        // Keep the window and texture alive without borrowing the host.
        unsafe {
            if let Some(toplevel) = window.window.toplevel() {
                let had_icon = window.applied_icon.replace(icon.is_some());
                if had_icon || icon.is_some() {
                    app_icon::apply(toplevel.as_ptr(), backend, icon.as_deref());
                }
            }
        }
    }
}

#[no_mangle]
pub extern "C" fn sp_run() {
    let event_loop = HOST.with_borrow_mut(|host| {
        let host = host.as_mut()?;
        if host.running {
            return None;
        }
        host.running = true;
        Some(Rc::clone(&host.event_loop))
    });
    if let Some(event_loop) = event_loop {
        event_loop.run();
        shutdown();
        *CONTROL.lock().unwrap() = None;
    }
}

#[no_mangle]
pub extern "C" fn sp_wake() {
    if let Some(control) = CONTROL.lock().unwrap().as_ref() {
        if !control.quitting {
            control.dispatch.post(|| {
                emit(0, SP_WAKE, null());
            });
        }
    }
}

#[no_mangle]
pub extern "C" fn sp_quit() {
    if let Some(control) = CONTROL.lock().unwrap().as_mut() {
        if !control.quitting {
            control.quitting = true;
            control.dispatch.post(shutdown);
        }
    }
}

fn shutdown() {
    if let Some(host) = HOST.take() {
        host.event_loop.quit();
        for (id, window) in host.windows {
            drop(window);
            if let Some(callback) = host.event {
                unsafe { callback(id, SP_CLOSED, null(), null()) };
            }
        }
    }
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
    title_bar_theme: i32,
) -> i32 {
    if id <= 0
        || title.is_null()
        || width <= 0
        || height <= 0
        || url.is_null()
        || transparent != 0
        || !matches!(borderless, 0 | 1)
        || title_bar_theme != 0
    {
        return 0;
    }
    let profile = if profile.is_null() {
        c""
    } else {
        CStr::from_ptr(profile)
    };
    if !profile.is_empty() && !valid_profile_key(profile) {
        return 0;
    }
    let url = CStr::from_ptr(url);
    let init_js = if init_js.is_null() {
        c""
    } else {
        CStr::from_ptr(init_js)
    };
    if (url == c"about:blank" && !init_js.is_empty())
        || (url != c"about:blank" && !assets::allowed(url))
    {
        return 0;
    }
    // Managed overrides supply a named profile scoped to their origin and
    // policy. Never negotiate grants on the shared default or a blank view.
    let media_policy = !profile.is_empty()
        && url != c"about:blank"
        && emit_with_source(id, SP_PERMISSION, c"enabled".as_ptr(), c"".as_ptr()) == 1;
    if media_policy && shutting_down() {
        return 0;
    }
    let result = HOST.with_borrow_mut(|host| {
        let Some(host) = host.as_mut() else { return 0 };
        if host.windows.contains_key(&id) {
            return 0;
        }
        let session = if profile.is_empty() {
            &host.profile
        } else {
            match host.named_profiles.entry(profile.to_owned()) {
                std::collections::btree_map::Entry::Occupied(profile) => profile.into_mut(),
                std::collections::btree_map::Entry::Vacant(slot) => {
                    let Ok(session) = Session::named(profile) else {
                        return 0;
                    };
                    slot.insert(session)
                }
            }
        };
        let Ok(view) = View::new(&host.context, session) else {
            return 0;
        };
        let media_policy = if media_policy {
            let Some(connection) = permission::Connection::new(view.as_ptr(), id) else {
                return 0;
            };
            Some(connection)
        } else {
            None
        };
        let ipc = if url == c"about:blank" {
            None
        } else {
            let Some(channel) = Channel::new(view.as_ptr(), id, init_js) else {
                return 0;
            };
            Some(channel)
        };
        let Ok(window) = Window::new(&view, CStr::from_ptr(title), width, height) else {
            return 0;
        };
        if borderless == 1 && !window.set_decorated(false) {
            return 0;
        }
        if window
            .on_close_request(move || close_requested(id))
            .is_err()
        {
            return 0;
        }
        let load_handler = g_signal_connect_data(
            view.as_ptr().cast(),
            c"load-changed".as_ptr(),
            Some(std::mem::transmute::<
                unsafe extern "C" fn(*mut WebKitWebView, WebKitLoadEvent, gpointer),
                unsafe extern "C" fn(),
            >(load_changed)),
            id as isize as gpointer,
            None,
            0,
        );
        if load_handler == 0 {
            return 0;
        }
        let policy_handler = g_signal_connect_data(
            view.as_ptr().cast(),
            c"decide-policy".as_ptr(),
            Some(std::mem::transmute::<
                unsafe extern "C" fn(
                    *mut WebKitWebView,
                    *mut WebKitPolicyDecision,
                    WebKitPolicyDecisionType,
                    gpointer,
                ) -> gboolean,
                unsafe extern "C" fn(),
            >(navigation_policy)),
            id as isize as gpointer,
            None,
            0,
        );
        if policy_handler == 0 {
            g_signal_handler_disconnect(view.as_ptr().cast(), load_handler);
            return 0;
        }
        let cursor_handler = g_signal_connect_data(
            view.as_ptr().cast(),
            c"notify::cursor".as_ptr(),
            Some(std::mem::transmute::<
                unsafe extern "C" fn(*mut GtkWidget, *mut GParamSpec, gpointer),
                unsafe extern "C" fn(),
            >(cursor_changed)),
            id as isize as gpointer,
            None,
            0,
        );
        if cursor_handler == 0 {
            g_signal_handler_disconnect(view.as_ptr().cast(), load_handler);
            g_signal_handler_disconnect(view.as_ptr().cast(), policy_handler);
            return 0;
        }
        host.windows.insert(
            id,
            Rc::new(NativeWindow {
                ipc,
                media_policy,
                window,
                view,
                load_handler,
                policy_handler,
                cursor_handler,
                start_uri: url.to_owned(),
                started: Cell::new(false),
                close_phase: Cell::new(ClosePhase::Open),
                icon: RefCell::new(None),
                applied_icon: Cell::new(false),
                cursor: Appearance::default(),
            }),
        );
        1
    });
    // Managed System windows open immediately after creation. The native
    // qualification library's default mode lets the C probe show them itself.
    if cfg!(feature = "managed-fixture") && result == 1 {
        sp_show(id);
    }
    result
}

#[no_mangle]
pub extern "C" fn sp_show(id: i32) {
    if let Some(window) = find_window(id) {
        if window.accepts_controls() {
            window.window.present();
            apply_current_icon(id, &window);
            if !window.started.replace(true) {
                unsafe {
                    webkit_web_view_load_uri(window.view.as_ptr(), window.start_uri.as_ptr())
                };
            }
        }
    }
}

#[no_mangle]
pub extern "C" fn sp_hide(id: i32) {
    if let Some(window) = find_window(id) {
        if window.accepts_controls() {
            window.window.hide();
        }
    }
}

#[no_mangle]
pub extern "C" fn sp_window_action(id: i32, action: i32) {
    if let Some(window) = find_window(id) {
        if window.accepts_controls() {
            window.window.action(action);
        }
    }
}

#[no_mangle]
pub extern "C" fn sp_extra(id: i32, kind: i32, owner_id: i32, _: *const c_char) -> i32 {
    if kind != SP_OWNER || id == owner_id {
        return 0;
    }
    let Some(window) = find_window(id).filter(|window| window.accepts_controls()) else {
        return 0;
    };
    let owner = if owner_id == 0 {
        // Managed owner teardown detaches the companion before requesting
        // its normal, cancellable close.
        None
    } else {
        let Some(owner) = find_window(owner_id).filter(|owner| !owner.is_closing()) else {
            return 0;
        };
        if window.is_closing() {
            return 0;
        }
        Some(owner)
    };
    if !window
        .window
        .set_owner(owner.as_ref().map(|owner| &owner.window))
    {
        return 0;
    }
    find_window(id).is_some_and(|active| Rc::ptr_eq(&active, &window) && active.accepts_controls())
        as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_control(
    id: i32,
    command: i32,
    a: i32,
    b: i32,
    text: *const c_char,
) -> i32 {
    let Some(window) = find_window(id) else {
        return 0;
    };
    if !window.accepts_controls() {
        return 0;
    }
    let accepted = match command {
        SP_TITLE => {
            let title = if text.is_null() {
                c""
            } else {
                CStr::from_ptr(text)
            };
            window.window.set_title(title)
        }
        SP_SIZE => window.window.set_size(a, b),
        SP_RESIZABLE if matches!(a, 0 | 1) => window.window.set_resizable(a != 0),
        SP_FULLSCREEN if matches!(a, 0 | 1) => {
            window.window.request_fullscreen(a != 0);
            true
        }
        SP_DECORATIONS if matches!(a, 0 | 1) => window.window.set_decorated(a != 0),
        SP_DECORATIONS_QUERY => return if window.window.is_decorated() { 1 } else { 2 },
        SP_ZOOM => window.view.set_zoom(a),
        SP_BACK => window.go(HistoryDirection::Back),
        SP_FORWARD => window.go(HistoryDirection::Forward),
        SP_NAVIGATE if !window.is_closing() && window.started.get() && !text.is_null() => {
            let uri = CStr::from_ptr(text);
            if !window.permits_navigation(uri) {
                return 0;
            }
            window.invalidate_media_request();
            webkit_web_view_load_uri(window.view.as_ptr(), uri.as_ptr());
            true
        }
        _ => false,
    };
    accepted as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_inspect(id: i32, out: *mut sp_window_info) -> i32 {
    let Some(window) = find_window(id) else {
        return 0;
    };
    if out.is_null() || !window.accepts_controls() {
        return 0;
    }
    let mut info = window.window.inspect(&window.view);
    info.can_back = window.has_history(HistoryDirection::Back) as i32;
    info.can_forward = window.has_history(HistoryDirection::Forward) as i32;
    out.write(info);
    1
}

#[no_mangle]
pub unsafe extern "C" fn sp_reload(id: i32) {
    let Some(window) = find_window(id) else {
        return;
    };
    if window.is_closing() || !window.started.get() {
        return;
    }
    let view = window.view.as_ptr();
    let uri = webkit_web_view_get_uri(view);
    if !uri.is_null() && window.permits_navigation(CStr::from_ptr(uri)) {
        window.invalidate_media_request();
        webkit_web_view_reload(view);
    }
}

#[no_mangle]
pub extern "C" fn sp_close(id: i32) {
    if let Some(window) = find_window(id) {
        if !window.is_closing() {
            if window.window.is_visible() {
                window.window.request_close();
            } else {
                close_requested(id);
            }
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_send(id: i32, message: *const c_char) {
    let Some(window) = find_window(id) else {
        return;
    };
    if window.is_closing() || message.is_null() {
        return;
    }
    if let Some(ipc) = &window.ipc {
        let view = window.view.as_ptr();
        let uri = webkit_web_view_get_uri(view);
        if !uri.is_null() {
            ipc.send(view, CStr::from_ptr(uri), CStr::from_ptr(message));
        }
    }
}

fn close_requested(id: i32) -> bool {
    let Some(window) = find_window(id) else {
        return true;
    };
    if window.is_closing() {
        return true;
    }
    window.close_phase.set(ClosePhase::Deciding);
    if emit(id, SP_CLOSING, null()) != 0 {
        window.close_phase.set(ClosePhase::Open);
    } else {
        window.close_phase.set(ClosePhase::Accepted);
        if let Some(ipc) = &window.ipc {
            ipc.retire();
        }
        // Finish after GTK's close-request emission has returned. This also
        // releases the view before the host receives the closed notification.
        if let Some(dispatch) =
            HOST.with_borrow(|host| Some(host.as_ref()?.event_loop.dispatcher()))
        {
            dispatch.post(move || finish_close(id));
        }
    }
    // The host removes the window from its registry before destroying it.
    true
}

fn finish_close(id: i32) {
    let window = HOST.with_borrow_mut(|host| host.as_mut()?.windows.remove(&id));
    if let Some(window) = window {
        drop(window);
        emit(id, SP_CLOSED, null());
    }
}

unsafe extern "C" fn load_changed(
    view: *mut WebKitWebView,
    stage: WebKitLoadEvent,
    data: gpointer,
) {
    let id = data as isize as i32;
    let Some(window) = find_window(id) else {
        return;
    };
    if window.view.as_ptr() != view || window.is_closing() {
        return;
    }
    if stage == WEBKIT_LOAD_STARTED {
        if let Some(ipc) = &window.ipc {
            ipc.retire();
        }
        return;
    }
    let uri = webkit_web_view_get_uri(view);
    if uri.is_null() || !window.permits_navigation(CStr::from_ptr(uri)) {
        return;
    }
    if stage == WEBKIT_LOAD_COMMITTED {
        if let Some(ipc) = &window.ipc {
            ipc.commit(CStr::from_ptr(uri));
        }
        emit(id, SP_COMMITTED, uri);
    } else if stage == WEBKIT_LOAD_FINISHED {
        if let Some(ipc) = &window.ipc {
            ipc.install(view, id, CStr::from_ptr(uri));
        } else {
            emit(id, SP_READY, uri);
        }
    }
}

pub(super) unsafe fn bridge_connected(
    id: i32,
    view: *mut WebKitWebView,
    token: &CStr,
    released: bool,
) {
    let Some(window) = find_window(id) else {
        return;
    };
    if window.view.as_ptr() != view || window.is_closing() {
        return;
    }
    let uri = webkit_web_view_get_uri(view);
    if let Some(ipc) = &window.ipc {
        if !uri.is_null() {
            if released {
                if ipc.released(CStr::from_ptr(uri), token) {
                    emit(id, SP_READY, uri);
                }
            } else {
                ipc.release(view, id, CStr::from_ptr(uri), token);
            }
        }
    }
}

pub(super) unsafe fn script_message(
    id: i32,
    manager: *mut WebKitUserContentManager,
    value: *mut JSCValue,
) {
    let Some(window) = find_window(id) else {
        return;
    };
    if window.is_closing() {
        return;
    }
    if let Some(ipc) = &window.ipc {
        let uri = webkit_web_view_get_uri(window.view.as_ptr());
        if !uri.is_null() {
            let source = CStr::from_ptr(uri);
            if let Some(payload) = ipc.receive(manager, source, value) {
                emit_with_source(id, SP_MESSAGE, payload.as_ptr(), source.as_ptr());
            }
        }
    }
}

unsafe extern "C" fn navigation_policy(
    view: *mut WebKitWebView,
    decision: *mut WebKitPolicyDecision,
    kind: WebKitPolicyDecisionType,
    data: gpointer,
) -> gboolean {
    if kind == WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION {
        let action = webkit_navigation_policy_decision_get_navigation_action(decision.cast());
        let request = webkit_navigation_action_get_request(action);
        let uri = webkit_uri_request_get_uri(request);
        if let Some(window) = find_window(data as isize as i32) {
            if window.view.as_ptr() == view
                && !window.is_closing()
                && !uri.is_null()
                && window.permits_navigation(CStr::from_ptr(uri))
                && emit(data as isize as i32, SP_NAVIGATING, uri) == 0
                && !window.is_closing()
            {
                window.invalidate_media_request();
                return 0;
            }
        }
    } else if kind != WEBKIT_POLICY_DECISION_TYPE_NEW_WINDOW_ACTION {
        return 0;
    }
    webkit_policy_decision_ignore(decision);
    1
}
