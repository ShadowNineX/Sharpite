//! Standalone GTK 4 and WebKitGTK 6 smoke probe.
use crate::{
    abi::sp_asset_stream,
    event_loop::{Dispatcher, EventLoop},
    gtk::*,
    webkit_asset_response::response,
    webview::{Context, Session, View},
    window::Window,
};
use std::{
    cell::Cell,
    ffi::{c_void, CStr},
    os::unix::ffi::OsStrExt,
    ptr::null,
    rc::Rc,
    sync::{
        atomic::{AtomicBool, AtomicUsize, Ordering},
        Arc, Mutex,
    },
    thread::{self, ThreadId},
};

const PAGE: &CStr = c"sharpite://localhost/index.html";
const DENIED: &CStr = c"sharpite://localhost/denied.css";
const SCRIPT: &CStr = c"sharpite://localhost/probe.js";
const STATUS: &CStr = c"sharpite://localhost/status";
const STATUS_BODY: &[u8] = b"qualified";
const HTML: &[u8] = br#"<!doctype html><meta charset="utf-8"><title>Sharpite GTK 4 probe</title>
<script>window.inlineScriptRan = true;</script>
<script src="/probe.js"></script>"#;
const JAVASCRIPT: &[u8] = br#"(async () => {
  if (window.inlineScriptRan) throw new Error('inline script escaped CSP');
  const response = await fetch('/status');
  if (response.status !== 202 || response.headers.get('x-sharpite-probe') !== 'shared response' ||
      await response.text() !== 'qualified') throw new Error('unexpected status response');
  const link = document.createElement('link');
  link.rel = 'stylesheet';
  link.href = 'sharpite://localhost/denied.css';
  const rejected = new Promise((resolve, reject) => {
    link.onload = () => reject(new Error('unexpected stylesheet'));
    link.onerror = resolve;
  });
  document.head.append(link);
  await rejected;
  window.webkit.messageHandlers.sharpite.postMessage(location.href);
})().catch(error => window.webkit.messageHandlers.sharpite.postMessage(String(error)));"#;

struct StreamStats {
    bytes: AtomicUsize,
    reads: AtomicUsize,
    closes: AtomicUsize,
}

// GIO can invoke the stream vfuncs from a worker thread.
static STREAM: StreamStats = StreamStats {
    bytes: AtomicUsize::new(0),
    reads: AtomicUsize::new(0),
    closes: AtomicUsize::new(0),
};

unsafe extern "C" fn read_html(
    data: *mut c_void,
    offset: i64,
    buffer: *mut c_void,
    len: i32,
) -> i32 {
    let stats = &*data.cast::<StreamStats>();
    let Ok(offset) = usize::try_from(offset) else {
        return -1;
    };
    if offset > HTML.len()
        || !(0..=65536).contains(&len)
        || stats.bytes.load(Ordering::Acquire) != offset
    {
        return -1;
    }
    // Force multiple native read callbacks.
    let count = (len as usize).min(32).min(HTML.len() - offset);
    if count > 0 {
        std::ptr::copy_nonoverlapping(HTML.as_ptr().add(offset), buffer.cast(), count);
        stats.reads.fetch_add(1, Ordering::Relaxed);
        stats.bytes.fetch_add(count, Ordering::Release);
    }
    count as i32
}

unsafe extern "C" fn close_html(data: *mut c_void) {
    (&*data.cast::<StreamStats>())
        .closes
        .fetch_add(1, Ordering::Release);
}

struct Probe {
    view: *mut WebKitWebView,
    main_loop: Rc<EventLoop>,
    served: Cell<bool>,
    rejected: Cell<bool>,
    completed: Cell<bool>,
    timed_out: Cell<bool>,
    queued_at_quit: Cell<bool>,
    ran_at_quit: Arc<AtomicBool>,
}

unsafe extern "C" fn asset(request: *mut WebKitURISchemeRequest, data: gpointer) {
    let probe = &*data.cast::<Probe>();
    let uri = webkit_uri_scheme_request_get_uri(request);
    if webkit_uri_scheme_request_get_web_view(request) == probe.view {
        if g_strcmp0(uri, PAGE.as_ptr()) == 0 && !probe.served.replace(true) {
            let stream = sp_asset_stream {
                ctx: (&STREAM as *const StreamStats).cast_mut().cast(),
                length: HTML.len() as i64,
                read: Some(read_html),
                close: Some(close_html),
                cancel: None,
            };
            response(
                request.cast(),
                200,
                c"text/html".as_ptr(),
                c"Content-Security-Policy: default-src 'self'; script-src 'self'; frame-src 'none'; frame-ancestors 'none'\r\n".as_ptr(),
                null(),
                0,
                &stream,
            );
            return;
        }
        if g_strcmp0(uri, SCRIPT.as_ptr()) == 0 {
            response(
                request.cast(),
                200,
                c"text/javascript".as_ptr(),
                null(),
                JAVASCRIPT.as_ptr().cast(),
                JAVASCRIPT.len() as i32,
                null(),
            );
            return;
        }
        if g_strcmp0(uri, STATUS.as_ptr()) == 0 {
            response(
                request.cast(),
                202,
                c"text/plain".as_ptr(),
                c"X-Sharpite-Probe: shared response\r\n".as_ptr(),
                STATUS_BODY.as_ptr().cast(),
                STATUS_BODY.len() as i32,
                null(),
            );
            return;
        }
        if g_strcmp0(uri, DENIED.as_ptr()) == 0 {
            probe.rejected.set(true);
        }
    }
    response(request.cast(), 404, null(), null(), null(), 0, null());
}

unsafe extern "C" fn message(
    _manager: *mut WebKitUserContentManager,
    value: *mut JSCValue,
    data: gpointer,
) {
    let probe = &*data.cast::<Probe>();
    if !value.is_null() && jsc_value_is_string(value) != 0 {
        let reply = jsc_value_to_string(value);
        let uri = webkit_web_view_get_uri(probe.view);
        probe.completed.set(
            probe.served.get()
                && probe.rejected.get()
                && g_strcmp0(uri, PAGE.as_ptr()) == 0
                && g_strcmp0(reply, PAGE.as_ptr()) == 0,
        );
        if !probe.completed.get() && !reply.is_null() {
            eprintln!(
                "GTK 4 probe result: {}",
                CStr::from_ptr(reply).to_string_lossy()
            );
        }
        g_free(reply.cast());
    }
    if !probe.completed.get() {
        probe.main_loop.quit();
    }
}

unsafe extern "C" fn check_stream_closed(data: gpointer) -> gboolean {
    let probe = &*data.cast::<Probe>();
    if probe.completed.get() && STREAM.closes.load(Ordering::Acquire) > 0 {
        let pending = Arc::clone(&probe.ran_at_quit);
        probe.queued_at_quit.set(
            probe
                .main_loop
                .dispatcher()
                .post(move || pending.store(true, Ordering::Release)),
        );
        probe.main_loop.quit();
    }
    1
}

unsafe extern "C" fn expire(data: gpointer) -> gboolean {
    let probe = &*data.cast::<Probe>();
    probe.timed_out.set(true);
    probe.main_loop.quit();
    0
}

unsafe extern "C" fn destroy_probe(data: gpointer) {
    drop(Box::from_raw(data.cast::<Probe>()));
}

type DispatchOrder = Arc<Mutex<Vec<(&'static str, ThreadId)>>>;

fn queue_dispatch_probe(dispatcher: &Dispatcher) -> Result<DispatchOrder, &'static str> {
    let order = DispatchOrder::default();
    let worker_order = Arc::clone(&order);
    let worker = dispatcher.clone();
    let queued = thread::spawn(move || {
        let nested = worker.clone();
        worker.post(move || {
            worker_order
                .lock()
                .unwrap()
                .push(("worker", thread::current().id()));
            nested.post(move || {
                worker_order
                    .lock()
                    .unwrap()
                    .push(("nested", thread::current().id()))
            });
        })
    })
    .join()
    .map_err(|_| "the GTK 4 dispatch probe's worker panicked")?;
    let ui_order = Arc::clone(&order);
    if !queued
        || !dispatcher.post(move || {
            ui_order
                .lock()
                .unwrap()
                .push(("ui", thread::current().id()))
        })
    {
        return Err("GTK 4 rejected a callback before starting its loop");
    }
    if !order.lock().unwrap().is_empty() {
        return Err("GTK 4 executed a queued callback inline");
    }
    Ok(order)
}

unsafe fn profiles() -> Result<(Context, View), &'static str> {
    let exe = std::env::current_exe().map_err(|_| "could not find the probe's output directory")?;
    let directory = exe
        .parent()
        .ok_or("could not find the probe's output directory")?;
    let data = directory.join("profile-data");
    let cache = directory.join("profile-cache");
    let context = Context::new()?;
    let persistent = Session::persistent(&data, &cache)?;
    let ephemeral = Session::ephemeral()?;
    let default = Session::default_profile()?;
    let view = View::new(&context, &persistent)?;
    let peer = View::new(&context, &persistent)?;
    let private = View::new(&context, &ephemeral)?;
    let ordinary = View::new(&context, &default)?;
    for (view, session) in [
        (&view, &persistent),
        (&peer, &persistent),
        (&private, &ephemeral),
        (&ordinary, &default),
    ] {
        if webkit_web_view_get_context(view.as_ptr()) != context.as_ptr()
            || webkit_web_view_get_network_session(view.as_ptr()) != session.as_ptr()
        {
            return Err("WebKit did not bind the requested context and profile to its view");
        }
    }

    if default.as_ptr() == persistent.as_ptr()
        || webkit_network_session_is_ephemeral(ephemeral.as_ptr()) == 0
        || webkit_network_session_is_ephemeral(persistent.as_ptr()) != 0
        || webkit_network_session_is_ephemeral(default.as_ptr()) != 0
    {
        return Err("WebKit did not isolate the requested profiles");
    }
    let store = webkit_network_session_get_website_data_manager(persistent.as_ptr());
    for (actual, expected) in [
        (
            webkit_website_data_manager_get_base_data_directory(store),
            data,
        ),
        (
            webkit_website_data_manager_get_base_cache_directory(store),
            cache,
        ),
    ] {
        if actual.is_null() || CStr::from_ptr(actual).to_bytes() != expected.as_os_str().as_bytes()
        {
            return Err("WebKit did not use the requested profile storage directory");
        }
    }
    println!("PASS: GTK 4 default, ephemeral and shared persistent profiles");
    Ok((context, view))
}

unsafe fn smoke() -> Result<(), &'static str> {
    if gtk_init_check() == 0 {
        return Err("GTK 4 could not open the display");
    }
    let display = gdk_display_get_default();
    if display.is_null() {
        return Err("GTK 4 returned no default display");
    }
    let backend = CStr::from_ptr(g_type_name_from_instance(display.cast()));
    match std::env::var("GDK_BACKEND").as_deref() {
        Ok("x11") if backend != c"GdkX11Display" => return Err("expected the X11 backend"),
        Ok("wayland") if backend != c"GdkWaylandDisplay" => {
            return Err("expected the Wayland backend")
        }
        _ => {}
    }

    let (context, browser) = profiles()?;
    let view = browser.as_ptr();
    let window = Window::new(&browser, c"Sharpite GTK 4 probe", 360, 180)?;
    let close_attempts = Rc::new(Cell::new(0));
    window.on_close_request({
        let close_attempts = Rc::clone(&close_attempts);
        move || {
            let attempts = close_attempts.get() + 1;
            close_attempts.set(attempts);
            attempts == 1
        }
    })?;
    let manager = webkit_web_view_get_user_content_manager(view);
    let main_loop = Rc::new(EventLoop::new()?);
    let dispatcher = main_loop.dispatcher();
    let dispatch_order = queue_dispatch_probe(&dispatcher)?;
    let ui = thread::current().id();
    let data = Box::into_raw(Box::new(Probe {
        view,
        main_loop: Rc::clone(&main_loop),
        served: Cell::new(false),
        rejected: Cell::new(false),
        completed: Cell::new(false),
        timed_out: Cell::new(false),
        queued_at_quit: Cell::new(false),
        ran_at_quit: Arc::new(AtomicBool::new(false)),
    }))
    .cast();
    let handler = g_signal_connect_data(
        manager.cast(),
        c"script-message-received::sharpite".as_ptr(),
        Some(std::mem::transmute::<
            unsafe extern "C" fn(*mut WebKitUserContentManager, *mut JSCValue, gpointer),
            unsafe extern "C" fn(),
        >(message)),
        data,
        None,
        0,
    );
    if handler == 0
        || webkit_user_content_manager_register_script_message_handler(
            manager,
            c"sharpite".as_ptr(),
            null(),
        ) == 0
    {
        if handler != 0 {
            g_signal_handler_disconnect(manager.cast(), handler);
        }
        destroy_probe(data);
        return Err("could not register WebKit's script message handler");
    }
    webkit_security_manager_register_uri_scheme_as_secure(
        webkit_web_context_get_security_manager(context.as_ptr()),
        c"sharpite".as_ptr(),
    );
    webkit_security_manager_register_uri_scheme_as_cors_enabled(
        webkit_web_context_get_security_manager(context.as_ptr()),
        c"sharpite".as_ptr(),
    );
    webkit_web_context_register_uri_scheme(
        context.as_ptr(),
        c"sharpite".as_ptr(),
        Some(asset),
        data,
        Some(destroy_probe),
    );
    let timer = g_timeout_add_seconds(20, Some(expire), data);
    let stream_timer = g_timeout_add(20, Some(check_stream_closed), data);
    window.present();
    webkit_web_view_load_uri(view, PAGE.as_ptr());
    main_loop.run();

    let probe = &*data.cast::<Probe>();
    let completed = probe.completed.get();
    let timed_out = probe.timed_out.get();
    if !timed_out {
        g_source_remove(timer);
    }
    g_source_remove(stream_timer);
    g_signal_handler_disconnect(manager.cast(), handler);
    if timed_out {
        return Err("timed out waiting for the local asset, stream close and script message");
    }
    if !completed {
        return Err("unexpected script message, URI or asset scope");
    }
    if dispatch_order.lock().unwrap().as_slice() != [("worker", ui), ("ui", ui), ("nested", ui)] {
        return Err("GTK 4 did not execute posted and nested callbacks in order on the UI thread");
    }
    if !probe.queued_at_quit.get()
        || probe.ran_at_quit.load(Ordering::Acquire)
        || Arc::strong_count(&probe.ran_at_quit) != 1
        || dispatcher.post(|| {})
    {
        return Err("GTK 4 did not cancel pending callbacks and reject new work at quit");
    }
    println!("PASS: GTK 4 queued worker, UI and nested callbacks on the GTK thread and canceled pending work at quit");
    if STREAM.bytes.load(Ordering::Acquire) != HTML.len()
        || STREAM.reads.load(Ordering::Acquire) < 2
        || STREAM.closes.load(Ordering::Acquire) != 1
    {
        return Err("unexpected GIO asset stream read or close count");
    }
    if !window.is_visible() {
        return Err("the GTK 4 window did not become visible");
    }
    window.request_close();
    if close_attempts.get() != 1 || !window.is_visible() {
        return Err("the first GTK 4 close request did not honor the veto");
    }
    window.request_close();
    if close_attempts.get() != 2 || window.is_visible() {
        return Err("the second GTK 4 close request did not close the window");
    }
    drop(window);
    if Rc::strong_count(&close_attempts) != 1 || !gtk_widget_get_parent(view.cast()).is_null() {
        return Err("GTK 4 retained the close callback or webview parent after disposal");
    }
    println!("PASS: GTK 4 window presented, vetoed the first close, then closed and released its callback and webview parent");
    println!(
        "PASS: GTK 4 and WebKitGTK 6 on {} streamed the page, closed the asset once, enforced CSP and scope, and returned HTTP status and headers",
        backend.to_string_lossy()
    );
    Ok(())
}

pub(super) fn run() -> std::process::ExitCode {
    match unsafe { smoke() } {
        Ok(()) => std::process::ExitCode::SUCCESS,
        Err(message) => {
            eprintln!("GTK 4 probe: {message}");
            std::process::ExitCode::FAILURE
        }
    }
}
