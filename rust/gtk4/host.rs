//! First native ABI slice for a GTK4 host. Only blank local test views are
//! accepted until document policy and callbacks are wired into the adapter.
use crate::{
    abi::{
        sp_asset_fn, sp_event_fn, sp_upload_fn, SP_CLOSED, SP_CLOSING, SP_COMMITTED, SP_READY,
        SP_WAKE,
    },
    event_loop::{Dispatcher, EventLoop},
    gtk::*,
    webview::{Context, Session, View},
    window::Window,
};
use std::{
    cell::{Cell, RefCell},
    collections::BTreeMap,
    ffi::{c_char, CStr, OsStr},
    ptr::null,
    rc::Rc,
    sync::{Mutex, OnceLock},
    thread::{self, ThreadId},
};

struct NativeWindow {
    window: Window,
    view: View,
    load_handler: std::ffi::c_ulong,
    started: Cell<bool>,
    closing: Cell<bool>,
}

impl Drop for NativeWindow {
    fn drop(&mut self) {
        unsafe {
            g_signal_handler_disconnect(self.view.as_ptr().cast(), self.load_handler);
        }
    }
}

struct Host {
    event: sp_event_fn,
    windows: BTreeMap<i32, Rc<NativeWindow>>,
    context: Context,
    profile: Session,
    event_loop: Rc<EventLoop>,
    running: bool,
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
    let callback = HOST.with_borrow(|host| host.as_ref().and_then(|host| host.event));
    callback.map_or(0, |callback| unsafe { callback(id, kind, value, null()) })
}

fn find_window(id: i32) -> Option<Rc<NativeWindow>> {
    HOST.with_borrow(|host| host.as_ref()?.windows.get(&id).cloned())
}

#[no_mangle]
pub unsafe extern "C" fn sp_init(
    events: sp_event_fn,
    assets: sp_asset_fn,
    uploads: sp_upload_fn,
) -> i32 {
    let mut control = CONTROL.lock().unwrap();
    let thread = thread::current().id();
    if control.is_some()
        || GTK_THREAD.get().is_some_and(|owner| *owner != thread)
        || events.is_none()
        || assets.is_none()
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
        windows: BTreeMap::new(),
        context,
        profile,
        event_loop: Rc::new(event_loop),
        running: false,
    }));
    *control = Some(Control {
        dispatch,
        quitting: false,
    });
    1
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
        || CStr::from_ptr(url) != c"about:blank"
        || (!init_js.is_null() && *init_js != 0)
        || (!profile.is_null() && *profile != 0)
        || transparent != 0
        || borderless != 0
        || title_bar_theme != 0
    {
        return 0;
    }
    HOST.with_borrow_mut(|host| {
        let Some(host) = host.as_mut() else { return 0 };
        if host.windows.contains_key(&id) {
            return 0;
        }
        let Ok(view) = View::new(&host.context, &host.profile) else {
            return 0;
        };
        let Ok(window) = Window::new(&view, CStr::from_ptr(title), width, height) else {
            return 0;
        };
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
        host.windows.insert(
            id,
            Rc::new(NativeWindow {
                window,
                view,
                load_handler,
                started: Cell::new(false),
                closing: Cell::new(false),
            }),
        );
        1
    })
}

#[no_mangle]
pub extern "C" fn sp_show(id: i32) {
    if let Some(window) = find_window(id) {
        if !window.closing.get() {
            window.window.present();
            if !window.started.replace(true) {
                unsafe { webkit_web_view_load_uri(window.view.as_ptr(), c"about:blank".as_ptr()) };
            }
        }
    }
}

#[no_mangle]
pub extern "C" fn sp_close(id: i32) {
    if let Some(window) = find_window(id) {
        if !window.closing.get() {
            if window.window.is_visible() {
                window.window.request_close();
            } else {
                close_requested(id);
            }
        }
    }
}

fn close_requested(id: i32) -> bool {
    let Some(window) = find_window(id) else {
        return true;
    };
    if window.closing.replace(true) {
        return true;
    }
    if emit(id, SP_CLOSING, null()) != 0 {
        window.closing.set(false);
    } else if let Some(dispatch) =
        HOST.with_borrow(|host| Some(host.as_ref()?.event_loop.dispatcher()))
    {
        // Finish after GTK's close-request emission has returned. This also
        // releases the view before the host receives the closed notification.
        dispatch.post(move || finish_close(id));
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
    if window.view.as_ptr() != view || window.closing.get() {
        return;
    }
    let uri = webkit_web_view_get_uri(view);
    if uri.is_null() || CStr::from_ptr(uri) != c"about:blank" {
        return;
    }
    match stage {
        WEBKIT_LOAD_COMMITTED => emit(id, SP_COMMITTED, uri),
        WEBKIT_LOAD_FINISHED => emit(id, SP_READY, uri),
        _ => 0,
    };
}
