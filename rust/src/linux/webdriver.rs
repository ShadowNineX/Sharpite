//! Opt-in WebKitGTK automation for isolated debug qualification adapters only.
use super::*;

static mut VIEW: *mut WebKitWebView = null_mut();

pub(super) fn requested() -> bool {
    std::env::var_os("SHARPITE_LINUX_WEBDRIVER").as_deref() == Some(std::ffi::OsStr::new("1"))
}

unsafe extern "C" fn create_view(
    _: *mut WebKitAutomationSession,
    _: gpointer,
) -> *mut WebKitWebView {
    VIEW
}

unsafe extern "C" fn close_view(_: *mut WebKitWebView, window: gpointer) {
    gtk_window_close(window.cast());
}

unsafe extern "C" fn started(
    _: *mut WebKitWebContext,
    session: *mut WebKitAutomationSession,
    _: gpointer,
) {
    g_signal_connect_data(
        session.cast(),
        b"create-web-view\0".as_ptr().cast(),
        Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
            create_view as *const (),
        )),
        null_mut(),
        None,
        0,
    );
}

pub(super) unsafe fn enable(
    context: *mut WebKitWebContext,
    view: *mut WebKitWebView,
    window: *mut GtkWidget,
) {
    // Only the first window participates; clear the pointer when the view is destroyed.
    if !VIEW.is_null() || view.is_null() {
        return;
    }
    VIEW = view;
    g_object_add_weak_pointer(view.cast(), &raw mut VIEW as *mut gpointer);
    g_signal_connect_data(
        view.cast(),
        b"close\0".as_ptr().cast(),
        Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
            close_view as *const (),
        )),
        window.cast(),
        None,
        0,
    );
    g_signal_connect_data(
        context.cast(),
        b"automation-started\0".as_ptr().cast(),
        Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
            started as *const (),
        )),
        null_mut(),
        None,
        0,
    );
    webkit_web_context_set_automation_allowed(context, 1);
}
