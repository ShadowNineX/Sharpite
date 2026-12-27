//! Standalone GTK 4 and WebKitGTK 6 smoke probe.
use std::{
    cell::Cell,
    ffi::{c_char, c_int, c_ulong, c_void, CStr},
    ptr::{null, null_mut},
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

// Object pointers are opaque. The declarations use the GTK 4, GLib and WebKitGTK 6 C ABI.
type Object = *mut c_void;
type Callback = unsafe extern "C" fn();

#[link(name = "gtk-4")]
extern "C" {
    fn gtk_init_check() -> c_int;
    fn gtk_window_new() -> Object;
    fn gtk_window_set_title(window: Object, title: *const c_char);
    fn gtk_window_set_default_size(window: Object, width: c_int, height: c_int);
    fn gtk_window_set_child(window: Object, child: Object);
    fn gtk_window_present(window: Object);
    fn gtk_window_destroy(window: Object);
    fn gdk_display_get_default() -> Object;
}

#[link(name = "webkitgtk-6.0")]
extern "C" {
    fn webkit_network_session_new_ephemeral() -> Object;
    fn webkit_web_context_get_default() -> Object;
    fn webkit_web_context_get_security_manager(context: Object) -> Object;
    fn webkit_security_manager_register_uri_scheme_as_secure(
        manager: Object,
        scheme: *const c_char,
    );
    fn webkit_web_context_register_uri_scheme(
        context: Object,
        scheme: *const c_char,
        callback: unsafe extern "C" fn(request: Object, data: Object),
        data: Object,
        destroy: Option<unsafe extern "C" fn(Object)>,
    );
    fn webkit_uri_scheme_request_get_uri(request: Object) -> *const c_char;
    fn webkit_uri_scheme_request_get_web_view(request: Object) -> Object;
    fn webkit_uri_scheme_request_finish(
        request: Object,
        stream: Object,
        length: i64,
        mime: *const c_char,
    );
    fn webkit_uri_scheme_request_finish_error(request: Object, error: Object);
    fn webkit_web_view_get_type() -> usize;
    fn webkit_web_view_get_uri(view: Object) -> *const c_char;
    fn webkit_web_view_get_user_content_manager(view: Object) -> Object;
    fn webkit_web_view_load_uri(view: Object, uri: *const c_char);
    fn webkit_user_content_manager_register_script_message_handler(
        manager: Object,
        name: *const c_char,
        world: *const c_char,
    ) -> c_int;
}

#[link(name = "javascriptcoregtk-6.0")]
extern "C" {
    fn jsc_value_is_string(value: Object) -> c_int;
    fn jsc_value_to_string(value: Object) -> *mut c_char;
}

#[link(name = "gio-2.0")]
extern "C" {
    fn g_memory_input_stream_new_from_data(
        data: *const c_void,
        length: isize,
        destroy: Option<unsafe extern "C" fn(Object)>,
    ) -> Object;
}

#[link(name = "gobject-2.0")]
extern "C" {
    fn g_object_new(kind: usize, first_property_name: *const c_char, ...) -> Object;
    fn g_object_ref(object: Object) -> Object;
    fn g_object_ref_sink(object: Object) -> Object;
    fn g_object_unref(object: Object);
    fn g_type_name_from_instance(object: Object) -> *const c_char;
    fn g_signal_connect_data(
        object: Object,
        signal: *const c_char,
        callback: Callback,
        data: Object,
        destroy: Option<unsafe extern "C" fn(Object, Object)>,
        flags: c_int,
    ) -> c_ulong;
    fn g_signal_handler_disconnect(object: Object, handler: c_ulong);
}

#[link(name = "glib-2.0")]
extern "C" {
    fn g_error_free(error: Object);
    fn g_error_new_literal(domain: u32, code: c_int, message: *const c_char) -> Object;
    fn g_quark_from_static_string(value: *const c_char) -> u32;
    fn g_free(data: Object);
    fn g_strcmp0(first: *const c_char, second: *const c_char) -> c_int;
    fn g_main_loop_new(context: Object, running: c_int) -> Object;
    fn g_main_loop_run(main_loop: Object);
    fn g_main_loop_quit(main_loop: Object);
    fn g_main_loop_unref(main_loop: Object);
    fn g_source_remove(id: u32) -> c_int;
    fn g_timeout_add_seconds(
        interval: u32,
        callback: unsafe extern "C" fn(Object) -> c_int,
        data: Object,
    ) -> u32;
}

struct Probe {
    view: Object,
    main_loop: Object,
    served: Cell<bool>,
    rejected: Cell<bool>,
    completed: Cell<bool>,
    timed_out: Cell<bool>,
}

unsafe extern "C" fn asset(request: Object, data: Object) {
    let probe = &*data.cast::<Probe>();
    let uri = webkit_uri_scheme_request_get_uri(request);
    if webkit_uri_scheme_request_get_web_view(request) == probe.view {
        if g_strcmp0(uri, PAGE.as_ptr()) == 0 && !probe.served.replace(true) {
            let stream = g_memory_input_stream_new_from_data(
                HTML.as_ptr().cast(),
                HTML.len() as isize,
                None,
            );
            webkit_uri_scheme_request_finish(
                request,
                stream,
                HTML.len() as i64,
                c"text/html".as_ptr(),
            );
            g_object_unref(stream);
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

unsafe extern "C" fn message(_manager: Object, value: Object, data: Object) {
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
    g_main_loop_quit(probe.main_loop);
}

unsafe extern "C" fn expire(data: Object) -> c_int {
    let probe = &*data.cast::<Probe>();
    probe.timed_out.set(true);
    g_main_loop_quit(probe.main_loop);
    0
}

unsafe extern "C" fn destroy_probe(data: Object) {
    drop(Box::from_raw(data.cast::<Probe>()));
}

unsafe fn run() -> Result<(), &'static str> {
    if gtk_init_check() == 0 {
        return Err("GTK 4 could not open the display");
    }
    let display = gdk_display_get_default();
    if display.is_null() {
        return Err("GTK 4 returned no default display");
    }
    let backend = CStr::from_ptr(g_type_name_from_instance(display));
    match std::env::var("GDK_BACKEND").as_deref() {
        Ok("x11") if backend != c"GdkX11Display" => return Err("expected the X11 backend"),
        Ok("wayland") if backend != c"GdkWaylandDisplay" => {
            return Err("expected the Wayland backend")
        }
        _ => {}
    }

    let context = webkit_web_context_get_default();
    let session = webkit_network_session_new_ephemeral();
    let view = g_object_new(
        webkit_web_view_get_type(),
        c"network-session".as_ptr(),
        session,
        null::<c_char>(),
    );
    g_object_unref(session);
    g_object_ref_sink(view);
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
    let window = gtk_window_new();
    g_object_ref(window);
    gtk_window_set_child(window, view);
    gtk_window_set_title(window, c"Sharpite GTK 4 probe".as_ptr());
    gtk_window_set_default_size(window, 360, 180);
    let handler = g_signal_connect_data(
        manager,
        c"script-message-received::sharpite".as_ptr(),
        std::mem::transmute::<unsafe extern "C" fn(Object, Object, Object), Callback>(message),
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
            g_signal_handler_disconnect(manager, handler);
        }
        destroy_probe(data);
        gtk_window_destroy(window);
        g_object_unref(window);
        g_object_unref(view);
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
        asset,
        data,
        Some(destroy_probe),
    );
    let timer = g_timeout_add_seconds(20, expire, data);
    gtk_window_present(window);
    webkit_web_view_load_uri(view, PAGE.as_ptr());
    g_main_loop_run(main_loop);

    let probe = &*data.cast::<Probe>();
    let completed = probe.completed.get();
    let timed_out = probe.timed_out.get();
    if !timed_out {
        g_source_remove(timer);
    }
    g_signal_handler_disconnect(manager, handler);
    gtk_window_destroy(window);
    g_object_unref(window);
    g_object_unref(view);
    g_main_loop_unref(main_loop);
    if timed_out {
        return Err("timed out waiting for the local asset and script message");
    }
    if !completed {
        return Err("unexpected script message, URI or asset scope");
    }
    println!(
        "PASS: GTK 4 and WebKitGTK 6 on {} served the local page, rejected an unregistered path and received a JSCValue message",
        backend.to_string_lossy()
    );
    Ok(())
}

fn main() -> std::process::ExitCode {
    match unsafe { run() } {
        Ok(()) => std::process::ExitCode::SUCCESS,
        Err(message) => {
            eprintln!("GTK 4 probe: {message}");
            std::process::ExitCode::FAILURE
        }
    }
}
