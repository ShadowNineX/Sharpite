use super::*;
use std::ffi::CStr;
use std::ptr::null;

const WEBSITE_KEY: &CStr = c"sharpite-about-website";
const MAX_ICON_SIDE: i32 = 1024;
const DISPLAY_ICON_SIDE: i32 = 128;
static mut ACTIVE: *mut GtkWidget = null_mut();

#[no_mangle]
pub extern "C" fn sp_gtk_about_available() -> i32 {
    1
}

// These fields have already been validated by the trusted managed menu builder.
// Check the protocol's bounds and URL restrictions again before showing GTK content.
unsafe fn bounded_text<'a>(value: *const c_char, maximum: usize) -> Option<&'a CStr> {
    let value = if value.is_null() {
        c""
    } else {
        CStr::from_ptr(value)
    };
    (value.to_bytes().len() <= maximum && value.to_str().is_ok()).then_some(value)
}

fn website_allowed(website: &CStr) -> bool {
    let value = website.to_bytes();
    let Some(rest) = value
        .strip_prefix(b"https://")
        .or_else(|| value.strip_prefix(b"http://"))
    else {
        return false;
    };
    let authority = rest
        .split(|byte| matches!(*byte, b'/' | b'?' | b'#'))
        .next()
        .unwrap_or_default();
    !authority.is_empty()
        && !authority.contains(&b'@')
        && !value
            .iter()
            .any(|byte| byte.is_ascii_control() || matches!(*byte, b' ' | b'\\'))
}

unsafe fn icon(width: i32, height: i32, pixels: *const u8, length: i32) -> Option<*mut GdkPixbuf> {
    if width == 0 && height == 0 && length == 0 {
        let fallback = app_icon::current();
        if !fallback.is_null() {
            g_object_ref(fallback.cast());
        }
        return Some(fallback);
    }
    if !(1..=MAX_ICON_SIDE).contains(&width)
        || !(1..=MAX_ICON_SIDE).contains(&height)
        || length != width * height * 4
        || pixels.is_null()
    {
        return None;
    }
    // GTK retains its own immutable copy after the managed pin is released.
    let bytes = g_bytes_new(pixels.cast(), length as gsize);
    let pixbuf =
        gdk_pixbuf_new_from_bytes(bytes, GDK_COLORSPACE_RGB, 1, 8, width, height, width * 4);
    g_bytes_unref(bytes);
    if pixbuf.is_null() {
        return None;
    }
    let side = width.max(height);
    if side <= DISPLAY_ICON_SIDE {
        return Some(pixbuf);
    }
    let scaled = gdk_pixbuf_scale_simple(
        pixbuf,
        (width * DISPLAY_ICON_SIDE / side).max(1),
        (height * DISPLAY_ICON_SIDE / side).max(1),
        GDK_INTERP_BILINEAR,
    );
    g_object_unref(pixbuf.cast());
    (!scaled.is_null()).then_some(scaled)
}

unsafe extern "C" fn closed(widget: *mut GtkWidget, _: gpointer) {
    if ACTIVE == widget {
        ACTIVE = null_mut();
    }
}

unsafe extern "C" fn response(widget: *mut GtkDialog, _: i32, _: gpointer) {
    gtk_widget_destroy(widget.cast());
}

unsafe fn configured_link(about: *mut GtkAboutDialog, uri: *const c_char) -> bool {
    let expected = g_object_get_data(about.cast(), WEBSITE_KEY.as_ptr()).cast::<c_char>();
    !expected.is_null() && !uri.is_null() && g_strcmp0(expected, uri) == 0
}

unsafe extern "C" fn activate_link(
    about: *mut GtkAboutDialog,
    uri: *const c_char,
    _: gpointer,
) -> gboolean {
    if QUITTING == 0 && ACTIVE == about.cast() && configured_link(about, uri) {
        gtk_show_uri_on_window(about.cast(), uri, gtk_get_current_event_time(), null_mut());
    }
    // Always consume the signal. GTK's default handler opens arbitrary link targets.
    1
}

pub(super) unsafe fn shutdown() {
    if !ACTIVE.is_null() {
        gtk_widget_destroy(ACTIVE);
    }
}

unsafe fn connect(widget: *mut GtkWidget, name: &CStr, handler: *const ()) {
    g_signal_connect_data(
        widget.cast(),
        name.as_ptr(),
        Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
            handler,
        )),
        null_mut(),
        None,
        0,
    );
}

#[no_mangle]
pub unsafe extern "C" fn sp_gtk_show_about(
    owner_id: i32,
    allow_ownerless: i32,
    name: *const c_char,
    version: *const c_char,
    comments: *const c_char,
    copyright: *const c_char,
    website: *const c_char,
    website_label: *const c_char,
    icon_width: i32,
    icon_height: i32,
    pixels: *const u8,
    length: i32,
) -> i32 {
    if matches!(EVENTS, None) || QUITTING != 0 || !matches!(allow_ownerless, 0 | 1) {
        return 0;
    }
    let window = lookup(owner_id);
    let owner = if window.is_null() || gtk_widget_in_destruction((*window).window) != 0 {
        null_mut()
    } else {
        let widget = (*window).window;
        let native = gtk_widget_get_window(widget);
        if allow_ownerless == 1
            && (gtk_widget_get_mapped(widget) == 0
                || native.is_null()
                || gdk_window_get_state(native) & GDK_WINDOW_STATE_ICONIFIED != 0)
        {
            null_mut()
        } else {
            widget
        }
    };
    if owner.is_null() && allow_ownerless == 0 {
        return 0;
    }
    let (Some(name), Some(version), Some(comments), Some(copyright), Some(website), Some(label)) = (
        bounded_text(name, 512),
        bounded_text(version, 1024),
        bounded_text(comments, 16_384),
        bounded_text(copyright, 1024),
        bounded_text(website, 2048),
        bounded_text(website_label, 512),
    ) else {
        return 0;
    };
    if !website.is_empty() && !website_allowed(website) {
        return 0;
    }
    let Some(logo) = icon(icon_width, icon_height, pixels, length) else {
        return 0;
    };
    shutdown();
    let widget = gtk_about_dialog_new();
    let dialog = widget.cast::<GtkAboutDialog>();
    ACTIVE = widget;
    connect(widget, c"destroy", closed as *const ());
    connect(widget, c"response", response as *const ());
    connect(widget, c"activate-link", activate_link as *const ());
    if !owner.is_null() {
        gtk_window_set_transient_for(widget.cast(), owner.cast());
        gtk_window_set_destroy_with_parent(widget.cast(), 1);
        gtk_window_set_modal(widget.cast(), 1);
    }
    gtk_about_dialog_set_program_name(dialog, text_or_null(name));
    if !version.is_empty() {
        // The stock version label parses markup, unlike the program name.
        let escaped = g_markup_escape_text(version.as_ptr(), -1);
        gtk_about_dialog_set_version(dialog, escaped);
        g_free(escaped.cast());
    }
    // GTK's credit and license views auto-link author-supplied strings. Keep those
    // details in this plain-text field; it is set with gtk_label_set_text.
    gtk_about_dialog_set_comments(dialog, text_or_null(comments));
    gtk_about_dialog_set_copyright(dialog, text_or_null(copyright));
    gtk_about_dialog_set_website_label(dialog, text_or_null(label));
    if !website.is_empty() {
        g_object_set_data_full(
            widget.cast(),
            WEBSITE_KEY.as_ptr(),
            g_strdup(website.as_ptr()).cast(),
            Some(g_free),
        );
        // GTK interpolates Website into a Pango markup attribute.
        let escaped = g_markup_escape_text(website.as_ptr(), -1);
        gtk_about_dialog_set_website(dialog, escaped);
        g_free(escaped.cast());
    }
    if !logo.is_null() {
        gtk_about_dialog_set_logo(dialog, logo);
        g_object_unref(logo.cast());
    }
    gtk_window_present(widget.cast());
    (ACTIVE == widget) as i32
}

fn text_or_null(value: &CStr) -> *const c_char {
    if value.is_empty() {
        null()
    } else {
        value.as_ptr()
    }
}

#[cfg(test)]
mod tests {
    use super::super::window::{sp_chromium_mode, sp_create_window, sp_init, sp_quit};
    use super::*;
    use std::time::{Duration, Instant};

    const NAME: &CStr = c"Sharpite <About> & test";
    const VERSION: &CStr = c"4.2 <preview> & stable";
    const BODY: &CStr = c"Authors: Ada <ada@fixture.invalid>\nLicense: <GPL> & deliberate\nCredits: https://inert.fixture.invalid/ \xE2\x98\x83";
    const WEBSITE: &CStr = c"https://about.fixture.invalid/?x=a&y=b";
    const WEBSITE_LABEL: &CStr = c"Website <sample> & details";
    const COPYRIGHT: &CStr = c"Copyright <notice> & creators";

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

    unsafe extern "C" fn upload(
        _: i32,
        _: *const c_char,
        _: *mut c_void,
        _: sp_read_body_fn,
    ) -> i32 {
        0
    }

    unsafe fn show(owner: i32, allow_ownerless: bool, pixels: &[u8; 8]) -> i32 {
        sp_gtk_show_about(
            owner,
            i32::from(allow_ownerless),
            NAME.as_ptr(),
            VERSION.as_ptr(),
            BODY.as_ptr(),
            COPYRIGHT.as_ptr(),
            WEBSITE.as_ptr(),
            WEBSITE_LABEL.as_ptr(),
            2,
            1,
            pixels.as_ptr(),
            pixels.len() as i32,
        )
    }

    unsafe fn has_label(widget: *mut GtkWidget, expected: &CStr) -> bool {
        if g_type_check_instance_is_a(widget.cast(), gtk_label_get_type()) != 0 {
            return g_strcmp0(gtk_label_get_text(widget.cast()), expected.as_ptr()) == 0;
        }
        if g_type_check_instance_is_a(widget.cast(), gtk_container_get_type()) == 0 {
            return false;
        }
        let children = gtk_container_get_children(widget.cast());
        let mut current = children;
        let mut found = false;
        while !current.is_null() && !found {
            found = has_label((*current).data.cast(), expected);
            current = (*current).next;
        }
        g_list_free(children);
        found
    }

    #[test]
    fn about_accepts_only_http_or_https_without_credentials() {
        for value in [WEBSITE, c"http://about.fixture.invalid"] {
            assert!(website_allowed(value));
        }
        for value in [
            c"https:///path",
            c"http://user@about.fixture.invalid",
            c"file:///tmp/fixture",
            c"https://about.fixture.invalid\\unexpected",
            c"https://about.fixture.invalid/a b",
            c"mailto:person@about.fixture.invalid",
        ] {
            assert!(!website_allowed(value));
        }
    }

    #[test]
    #[ignore = "requires an isolated X11 or Wayland desktop"]
    fn about_is_native_owned_plain_and_copies_icon() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        unsafe {
            assert_eq!(sp_chromium_mode(), 1);
            assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
            assert_eq!(
                sp_create_window(
                    1,
                    c"About owner fixture".as_ptr(),
                    240,
                    140,
                    c"about:blank".as_ptr(),
                    c"".as_ptr(),
                    0,
                    0,
                    c"".as_ptr(),
                    SP_THEME_SYSTEM,
                ),
                1
            );
            let owner = (*lookup(1)).window;
            let mut pixels = [17, 83, 171, 255, 121, 21, 33, 255];
            assert_eq!(show(99, false, &pixels), 0);
            assert_eq!(show(1, false, &pixels), 1);
            let dialog = ACTIVE.cast::<GtkAboutDialog>();
            assert_eq!(gtk_window_get_transient_for(dialog.cast()), owner.cast());
            assert_ne!(gtk_window_get_modal(dialog.cast()), 0);
            for text in [NAME, VERSION, BODY, WEBSITE_LABEL, COPYRIGHT] {
                assert!(
                    has_label(dialog.cast(), text),
                    "Missing dialog label {text:?}"
                );
            }
            assert!(configured_link(dialog, WEBSITE.as_ptr()));
            assert!(!configured_link(
                dialog,
                c"https://inert.fixture.invalid/".as_ptr()
            ));
            assert!(!configured_link(
                dialog,
                c"mailto:ada@fixture.invalid".as_ptr()
            ));
            assert_eq!(
                CStr::from_ptr(gtk_about_dialog_get_website(dialog)),
                c"https://about.fixture.invalid/?x=a&amp;y=b"
            );
            let pixbuf = gtk_about_dialog_get_logo(dialog);
            assert!(!pixbuf.is_null());
            pixels.fill(0);
            assert_eq!(
                std::slice::from_raw_parts(gdk_pixbuf_read_pixels(pixbuf), pixels.len()),
                &[17, 83, 171, 255, 121, 21, 33, 255]
            );

            gtk_dialog_response(dialog.cast(), GTK_RESPONSE_CLOSE);
            assert!(ACTIVE.is_null());
            gtk_widget_hide(owner);
            assert_eq!(show(1, true, &pixels), 1);
            assert!(gtk_window_get_transient_for(ACTIVE.cast()).is_null());
            gtk_dialog_response(ACTIVE.cast(), GTK_RESPONSE_CLOSE);
            assert!(ACTIVE.is_null());

            assert_eq!(show(1, false, &pixels), 1);
            gtk_widget_destroy(owner);
            assert!(ACTIVE.is_null());
            assert_eq!(show(1, false, &pixels), 0);

            assert_eq!(show(0, true, &pixels), 1);
            assert!(gtk_window_get_transient_for(ACTIVE.cast()).is_null());
            assert_eq!(gtk_window_get_modal(ACTIVE.cast()), 0);
            sp_quit();
            let started = Instant::now();
            while !ACTIVE.is_null() && started.elapsed() < Duration::from_secs(2) {
                g_main_context_iteration(null_mut(), 0);
            }
            assert!(ACTIVE.is_null());
        }
    }
}
