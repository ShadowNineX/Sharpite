//! Standalone GTK 4 and WebKitGTK 6 smoke probe.
use crate::{abi::sp_asset_stream, gio_asset_stream, gtk::*};
use std::{
    cell::Cell,
    ffi::{c_char, c_void, CStr},
    ptr::{null, null_mut},
    sync::atomic::{AtomicUsize, Ordering},
};

const PAGE: &CStr = c"sharpite://localhost/index.html";
const DENIED: &CStr = c"sharpite://localhost/denied.css";
const HTML: &[u8] = br#"<!doctype html><meta charset="utf-8"><title>Sharpite GTK 4 probe</title>
<script>
  const link = document.createElement('link');
  link.rel = 'stylesheet';
  link.href = 'sharpite://localhost/denied.css';
  link.onload = () => window.webkit.messageHandlers.sharpite.postMessage('unexpected stylesheet');
  link.onerror = () => window.webkit.messageHandlers.sharpite.postMessage(location.href);
  document.head.append(link);
</script>"#;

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
    main_loop: *mut GMainLoop,
    served: Cell<bool>,
    rejected: Cell<bool>,
    completed: Cell<bool>,
    timed_out: Cell<bool>,
}

unsafe extern "C" fn asset(request: *mut WebKitURISchemeRequest, data: gpointer) {
    let probe = &*data.cast::<Probe>();
    let uri = webkit_uri_scheme_request_get_uri(request);
    if webkit_uri_scheme_request_get_web_view(request) == probe.view {
        if g_strcmp0(uri, PAGE.as_ptr()) == 0 && !probe.served.replace(true) {
            let stream = gio_asset_stream::new_stream(sp_asset_stream {
                ctx: (&STREAM as *const StreamStats).cast_mut().cast(),
                length: HTML.len() as i64,
                read: Some(read_html),
                close: Some(close_html),
                cancel: None,
            });
            webkit_uri_scheme_request_finish(
                request,
                stream,
                HTML.len() as _,
                c"text/html".as_ptr(),
            );
            g_object_unref(stream.cast());
            return;
        }
        if g_strcmp0(uri, DENIED.as_ptr()) == 0 {
            probe.rejected.set(true);
        }
    }
    let domain = g_quark_from_static_string(c"org.sharpite.gtk4.probe".as_ptr());
    let error = g_error_new_literal(domain, 1, c"URI outside the probe asset scope".as_ptr());
    webkit_uri_scheme_request_finish_error(request, error);
    g_error_free(error);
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
        g_free(reply.cast());
    }
    if !probe.completed.get() {
        g_main_loop_quit(probe.main_loop);
    }
}

unsafe extern "C" fn check_stream_closed(data: gpointer) -> gboolean {
    let probe = &*data.cast::<Probe>();
    if probe.completed.get() && STREAM.closes.load(Ordering::Acquire) > 0 {
        g_main_loop_quit(probe.main_loop);
    }
    1
}

unsafe extern "C" fn expire(data: gpointer) -> gboolean {
    let probe = &*data.cast::<Probe>();
    probe.timed_out.set(true);
    g_main_loop_quit(probe.main_loop);
    0
}

unsafe extern "C" fn destroy_probe(data: gpointer) {
    drop(Box::from_raw(data.cast::<Probe>()));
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

    let context = webkit_web_context_get_default();
    let session = webkit_network_session_new_ephemeral();
    let view: *mut WebKitWebView = g_object_new(
        webkit_web_view_get_type(),
        c"network-session".as_ptr(),
        session,
        null::<c_char>(),
    )
    .cast();
    g_object_unref(session.cast());
    g_object_ref_sink(view.cast());
    let manager = webkit_web_view_get_user_content_manager(view);
    let main_loop = g_main_loop_new(null_mut(), 0);
    let data = Box::into_raw(Box::new(Probe {
        view,
        main_loop,
        served: Cell::new(false),
        rejected: Cell::new(false),
        completed: Cell::new(false),
        timed_out: Cell::new(false),
    }))
    .cast();
    let window: *mut GtkWindow = gtk_window_new().cast();
    g_object_ref(window.cast());
    gtk_window_set_child(window, view.cast());
    gtk_window_set_title(window, c"Sharpite GTK 4 probe".as_ptr());
    gtk_window_set_default_size(window, 360, 180);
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
        gtk_window_destroy(window);
        g_object_unref(window.cast());
        g_object_unref(view.cast());
        g_main_loop_unref(main_loop);
        return Err("could not register WebKit's script message handler");
    }
    webkit_security_manager_register_uri_scheme_as_secure(
        webkit_web_context_get_security_manager(context),
        c"sharpite".as_ptr(),
    );
    webkit_web_context_register_uri_scheme(
        context,
        c"sharpite".as_ptr(),
        Some(asset),
        data,
        Some(destroy_probe),
    );
    let timer = g_timeout_add_seconds(20, Some(expire), data);
    let stream_timer = g_timeout_add(20, Some(check_stream_closed), data);
    gtk_window_present(window);
    webkit_web_view_load_uri(view, PAGE.as_ptr());
    g_main_loop_run(main_loop);

    let probe = &*data.cast::<Probe>();
    let completed = probe.completed.get();
    let timed_out = probe.timed_out.get();
    if !timed_out {
        g_source_remove(timer);
    }
    g_source_remove(stream_timer);
    g_signal_handler_disconnect(manager.cast(), handler);
    gtk_window_destroy(window);
    g_object_unref(window.cast());
    g_object_unref(view.cast());
    g_main_loop_unref(main_loop);
    if timed_out {
        return Err("timed out waiting for the local asset, stream close and script message");
    }
    if !completed {
        return Err("unexpected script message, URI or asset scope");
    }
    if STREAM.bytes.load(Ordering::Acquire) != HTML.len()
        || STREAM.reads.load(Ordering::Acquire) < 2
        || STREAM.closes.load(Ordering::Acquire) != 1
    {
        return Err("unexpected GIO asset stream read or close count");
    }
    println!(
        "PASS: GTK 4 and WebKitGTK 6 on {} streamed the local page, closed the GIO asset once, rejected an unregistered path and received a JSCValue message",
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
