use super::*;
use std::ffi::c_char;
use std::ptr::null_mut;

static mut OUTCOME: i32 = 1;

unsafe extern "C" fn timeout(_: gpointer) -> gboolean {
    eprintln!("Browser smoke timed out.");
    gtk_main_quit();
    0
}
unsafe extern "C" fn title_changed(object: *mut GObject, _: *mut GParamSpec, _: gpointer) {
    let title = webkit_web_view_get_title(object.cast());
    if g_strcmp0(title, b"SHARPITE_BROWSER_PASS\0".as_ptr().cast()) == 0 {
        OUTCOME = 0;
        gtk_main_quit();
    } else if g_strcmp0(title, b"SHARPITE_BROWSER_FAIL\0".as_ptr().cast()) == 0 {
        eprintln!("Browser smoke page reported failure.");
        gtk_main_quit();
    }
}
unsafe extern "C" fn cookie_added(object: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let mut error = null_mut();
    if webkit_cookie_manager_add_cookie_finish(object.cast(), result, &mut error) == 0 {
        eprintln!("Could not set browser test cookie.");
        if !error.is_null() {
            g_error_free(error);
        }
        gtk_main_quit();
        return;
    }
    webkit_web_view_load_uri(
        data.cast(),
        g_getenv(b"SHARPITE_TEST_ORIGIN\0".as_ptr().cast()),
    );
}

pub(super) unsafe fn run(args: &[String]) -> i32 {
    let credential = g_getenv(b"SHARPITE_TEST_CREDENTIAL\0".as_ptr().cast());
    let origin = g_getenv(b"SHARPITE_TEST_ORIGIN\0".as_ptr().cast());
    if credential.is_null()
        || *credential == 0
        || origin.is_null()
        || g_str_has_prefix(origin, b"http://127.0.0.1:\0".as_ptr().cast()) == 0
    {
        eprintln!("Missing browser smoke configuration.");
        return 1;
    }
    if args.iter().any(|arg| arg.as_bytes().contains(&0)) {
        eprintln!("Invalid browser fixture argument.");
        return 1;
    }
    let mut args: Vec<Vec<u8>> = args
        .iter()
        .map(|arg| {
            let mut bytes = arg.as_bytes().to_vec();
            bytes.push(0);
            bytes
        })
        .collect();
    let mut argv: Vec<*mut c_char> = args.iter_mut().map(|s| s.as_mut_ptr().cast()).collect();
    argv.push(null_mut());
    let mut argc = args.len() as i32;
    let mut argv_ptr = argv.as_mut_ptr();
    gtk_init(&mut argc, &mut argv_ptr);
    OUTCOME = 1;
    let context = webkit_web_context_new_ephemeral();
    let view = webkit_web_view_new_with_context(context);
    let window = gtk_window_new(GTK_WINDOW_TOPLEVEL);
    gtk_container_add(window.cast(), view);
    g_signal_connect_data(
        view.cast(),
        b"notify::title\0".as_ptr().cast(),
        Some(std::mem::transmute::<
            unsafe extern "C" fn(*mut GObject, *mut GParamSpec, gpointer),
            unsafe extern "C" fn(),
        >(title_changed)),
        null_mut(),
        None,
        0,
    );
    gtk_widget_show_all(window);
    let cookie = soup_cookie_new(
        b"sharpite_smoke\0".as_ptr().cast(),
        credential,
        b"127.0.0.1\0".as_ptr().cast(),
        b"/\0".as_ptr().cast(),
        -1,
    );
    soup_cookie_set_http_only(cookie, 1);
    webkit_cookie_manager_add_cookie(
        webkit_web_context_get_cookie_manager(context),
        cookie,
        null_mut(),
        Some(cookie_added),
        view.cast(),
    );
    soup_cookie_free(cookie);
    g_timeout_add_seconds(25, Some(timeout), null_mut());
    gtk_main();
    gtk_widget_destroy(window);
    g_object_unref(context.cast());
    OUTCOME
}
