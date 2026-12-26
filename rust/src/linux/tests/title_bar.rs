//! X11 GTK title-bar and file chooser integration fixture.
use super::super::*;
use super::super::{services::*, window::*};
use std::{
    ffi::{c_char, c_void, CStr},
    ptr::{null, null_mut},
};

unsafe extern "C" fn event(_: i32, _: i32, _: *const c_char, _: *const c_char) -> i32 {
    0
}
unsafe extern "C" fn asset(
    _: i32,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *mut c_void,
    _: sp_asset_reply_fn,
) {
}
unsafe extern "C" fn upload(_: i32, _: *const c_char, _: *mut c_void, _: sp_read_body_fn) -> i32 {
    0
}
unsafe extern "C" fn inspect(data: gpointer) -> gboolean {
    let kind = data as isize as i32;
    let list = gtk_window_list_toplevels();
    let mut item = list;
    let mut chooser: *mut GtkFileChooser = null_mut();
    while !item.is_null() {
        let widget = (*item).data.cast::<GtkWidget>();
        if g_type_check_instance_is_a(widget.cast(), gtk_file_chooser_dialog_get_type()) != 0
            && gtk_widget_get_visible(widget) != 0
        {
            chooser = widget.cast();
        }
        item = (*item).next;
    }
    g_list_free(list);
    if chooser.is_null() {
        return 1;
    }
    let folder = gtk_file_chooser_get_current_folder(chooser);
    let ready = !folder.is_null() && g_strcmp0(folder, g_get_tmp_dir()) == 0;
    g_free(folder.cast());
    if !ready {
        return 1;
    }
    assert_eq!(
        g_strcmp0(
            gtk_window_get_title(chooser.cast()),
            c"Test picker".as_ptr()
        ),
        0
    );
    assert_eq!(
        gtk_file_chooser_get_select_multiple(chooser) != 0,
        kind == SP_OPEN_FILES
    );
    let filter = gtk_file_chooser_get_filter(chooser);
    if kind == SP_OPEN_FOLDER {
        assert!(filter.is_null());
    } else {
        assert!(!filter.is_null());
        let mut info: GtkFileFilterInfo = std::mem::zeroed();
        info.contains = GTK_FILE_FILTER_DISPLAY_NAME;
        info.display_name = c"server.ZiP".as_ptr();
        assert_ne!(gtk_file_filter_filter(filter, &info), 0);
        info.display_name = c"server.jar".as_ptr();
        assert_ne!(gtk_file_filter_filter(filter, &info), 0);
        info.display_name = c"server.zip.txt".as_ptr();
        assert_eq!(gtk_file_filter_filter(filter, &info), 0);
    }
    gtk_dialog_response(chooser.cast(), GTK_RESPONSE_CANCEL);
    0
}
unsafe extern "C" fn result(
    ctx: *mut c_void,
    status: i32,
    _: *const c_char,
    _: *const c_void,
    length: i32,
) {
    assert_eq!(status, 204);
    assert_eq!(length, 0);
    *ctx.cast::<i32>() += 1;
}
unsafe extern "C" fn timeout(_: gpointer) -> gboolean {
    eprintln!("Timed out waiting for the GTK picker to load the starting folder");
    std::process::exit(1);
}
unsafe fn check_dialog(kind: i32) {
    let mut replies = 0;
    let timer = g_timeout_add_seconds(10, Some(timeout), null_mut());
    g_timeout_add(20, Some(inspect), kind as isize as gpointer);
    sp_dialog_ex(
        1,
        kind,
        c"Test picker".as_ptr(),
        c"server.zip".as_ptr(),
        g_get_tmp_dir(),
        if kind == SP_OPEN_FOLDER {
            null()
        } else {
            c"zip,jar".as_ptr()
        },
        (&mut replies as *mut i32).cast(),
        Some(result),
    );
    g_source_remove(timer);
    assert_eq!(replies, 1);
}
unsafe fn check_variant(widget: *mut GtkWidget, expected: Option<&CStr>) {
    let mut data: *mut u8 = null_mut();
    let mut size = 0;
    let found = gdk_property_get(
        gtk_widget_get_window(widget),
        gdk_atom_intern_static_string(c"_GTK_THEME_VARIANT".as_ptr()),
        gdk_atom_intern_static_string(c"UTF8_STRING".as_ptr()),
        0,
        128,
        0,
        null_mut(),
        null_mut(),
        &mut size,
        &mut data,
    );
    if let Some(expected) = expected {
        assert_ne!(found, 0);
        assert_eq!(size as usize, expected.to_bytes().len());
        assert!(!data.is_null());
        assert_eq!(
            std::slice::from_raw_parts(data, size as usize),
            expected.to_bytes()
        );
    } else {
        assert!(found == 0 || size == 0);
    }
    g_free(data.cast());
}
unsafe fn check_overlay(parent: *mut GtkWidget) {
    assert_ne!(
        sp_create_window(
            2,
            c"Overlay".as_ptr(),
            180,
            90,
            c"about:blank".as_ptr(),
            c"".as_ptr(),
            0,
            1,
            c"".as_ptr(),
            SP_THEME_SYSTEM
        ),
        0
    );
    let widget = (*lookup(2)).window;
    let window = widget.cast::<GtkWindow>();
    let surface = gtk_widget_get_window(widget);
    let display = gtk_widget_get_display(widget);
    let x = gdk_x11_display_get_xdisplay(display);
    let xid = gdk_x11_window_get_xid(surface);
    assert_eq!(sp_extra(2, SP_OWNER, 1, null()), 1);
    assert_eq!(gtk_window_get_transient_for(window), parent.cast());
    assert_eq!(sp_extra(2, SP_OWNER, 2, null()), 0);
    assert_eq!(sp_extra(2, SP_OWNER, 3, null()), 0);
    assert_eq!(gtk_window_get_transient_for(window), parent.cast());
    assert_eq!(sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 1, null()), 0);
    assert_eq!(sp_extra(2, SP_IGNORE_CURSOR_EVENTS, 2, null()), 0);
    for ignore in [0, 1, 0] {
        assert_eq!(sp_extra(2, SP_FOCUSABLE, 1 - ignore, null()), 1);
        assert_eq!(sp_extra(2, SP_IGNORE_CURSOR_EVENTS, ignore, null()), 1);
        gdk_display_sync(display);
        assert_eq!(gtk_window_get_accept_focus(window), 1 - ignore);
        assert_eq!(gtk_window_get_focus_on_map(window), 1 - ignore);
        // Check the server's target without injecting events or moving the pointer.
        // Only a private Xvfb with no window manager has direct root children.
        if std::env::var_os("SHARPITE_TEST_XVFB_TARGET").is_some() {
            let (mut px, mut py, mut child) = (0, 0, 0);
            assert_ne!(
                XTranslateCoordinates(
                    x,
                    xid,
                    XDefaultRootWindow(x),
                    40,
                    40,
                    &mut px,
                    &mut py,
                    &mut child
                ),
                0
            );
            assert_eq!(child == xid, ignore == 0);
        }
    }
    assert_eq!(sp_extra(2, SP_OWNER, 0, null()), 1);
    assert!(gtk_window_get_transient_for(window).is_null());
    sp_close(2);
    println!("PASS X11 focus, input regions and transient window ownership");
}

pub(super) unsafe fn run(_args: Vec<String>) -> i32 {
    g_setenv(c"GDK_BACKEND".as_ptr(), c"x11".as_ptr(), 1);
    assert_ne!(sp_chromium_mode(), 0);
    assert_ne!(sp_init(Some(event), Some(asset), Some(upload)), 0);
    if gdk_selection_owner_get(gdk_atom_intern_static_string(
        c"_NET_SYSTEM_TRAY_S0".as_ptr(),
    ))
    .is_null()
    {
        assert_eq!(
            sp_tray(c"Test".as_ptr(), c"".as_ptr(), c"Open\nQuit".as_ptr()),
            SP_TRAY_PENDING
        );
        assert_eq!(
            sp_tray(c"Test".as_ptr(), c"".as_ptr(), c"Quit\nOpen".as_ptr()),
            SP_TRAY_PENDING
        );
    }
    assert_ne!(
        sp_create_window(
            1,
            c"Sharpite frame".as_ptr(),
            360,
            180,
            c"about:blank".as_ptr(),
            c"".as_ptr(),
            0,
            0,
            c"".as_ptr(),
            SP_THEME_DARK
        ),
        0
    );
    let list = gtk_window_list_toplevels();
    let mut item = list;
    let mut window: *mut GtkWidget = null_mut();
    while !item.is_null() {
        let w = (*item).data.cast::<GtkWidget>();
        if g_strcmp0(gtk_window_get_title(w.cast()), c"Sharpite frame".as_ptr()) == 0 {
            window = w;
        }
        item = (*item).next;
    }
    g_list_free(list);
    assert!(!window.is_null());
    check_variant(window, Some(c"dark"));
    gtk_widget_hide(window);
    gtk_widget_show_all(window);
    check_variant(window, Some(c"dark"));
    assert_ne!(
        sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_LIGHT, c"".as_ptr()),
        0
    );
    check_variant(window, Some(c"light"));
    assert_ne!(
        sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_SYSTEM, c"".as_ptr()),
        0
    );
    check_variant(window, if sp_theme() == 1 { Some(c"dark") } else { None });
    assert_eq!(sp_extra(1, SP_TITLE_BAR_THEME, 3, c"".as_ptr()), 0);
    check_overlay(window);
    for kind in [SP_OPEN_FILE, SP_OPEN_FILES, SP_SAVE_FILE, SP_OPEN_FOLDER] {
        check_dialog(kind);
    }
    println!("PASS GTK chooser modes, initial folder, extension filters and cancellation");
    sp_quit();
    println!("PASS X11 title bar creation, remapping, light override and system reset");
    0
}
