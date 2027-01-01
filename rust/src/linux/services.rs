use super::*;
use crate::file_dialog_filters::{parse_named_filters, NamedFilter};
use std::ffi::{c_char, CStr};
use std::ptr::{null, null_mut};

mod message_buttons;

#[cfg(test)]
#[path = "message_dialog_fixture.rs"]
mod message_dialog_fixture;

#[cfg(test)]
#[path = "native_file_picker_fixture.rs"]
mod native_file_picker_fixture;

#[no_mangle]
pub unsafe extern "C" fn sp_notify(title: *const c_char, body: *const c_char) -> i32 {
    let bus = g_bus_get_sync(G_BUS_TYPE_SESSION, null_mut(), null_mut());
    if bus.is_null() {
        return SP_NOTIFICATION_UNAVAILABLE;
    }
    let mut actions: GVariantBuilder = std::mem::zeroed();
    let mut hints: GVariantBuilder = std::mem::zeroed();
    let actions_type = g_variant_type_new(b"as\0".as_ptr().cast());
    let hints_type = g_variant_type_new(b"a{sv}\0".as_ptr().cast());
    g_variant_builder_init(&mut actions, actions_type);
    g_variant_builder_init(&mut hints, hints_type);
    let empty = b"\0".as_ptr().cast::<c_char>();
    let arguments = g_variant_new(
        b"(susssasa{sv}i)\0".as_ptr().cast(),
        b"Sharpite\0".as_ptr().cast::<c_char>(),
        0u32,
        empty,
        if title.is_null() { empty } else { title },
        if body.is_null() { empty } else { body },
        &mut actions,
        &mut hints,
        -1i32,
    );
    g_variant_type_free(actions_type);
    g_variant_type_free(hints_type);
    g_dbus_connection_call(
        bus,
        b"org.freedesktop.Notifications\0".as_ptr().cast(),
        b"/org/freedesktop/Notifications\0".as_ptr().cast(),
        b"org.freedesktop.Notifications\0".as_ptr().cast(),
        b"Notify\0".as_ptr().cast(),
        arguments,
        null(),
        G_DBUS_CALL_FLAGS_NONE,
        -1,
        null_mut(),
        None,
        null_mut(),
    );
    g_object_unref(bus.cast());
    SP_NOTIFICATION_SUBMITTED
}

#[no_mangle]
pub unsafe extern "C" fn sp_open_url(url: *const c_char) -> i32 {
    if url.is_null() {
        return 0;
    }
    let mut error = null_mut();
    let result = gtk_show_uri_on_window(null_mut(), url, 0, &mut error);
    if !error.is_null() {
        g_error_free(error);
    }
    result
}

#[no_mangle]
pub unsafe extern "C" fn sp_open_path(path: *const c_char) -> i32 {
    if path.is_null() {
        return 0;
    }
    let uri = g_filename_to_uri(path, null(), null_mut());
    if uri.is_null() {
        return 0;
    }
    let result = g_app_info_launch_default_for_uri(uri, null_mut(), null_mut());
    g_free(uri.cast());
    result
}

#[no_mangle]
pub unsafe extern "C" fn sp_reveal_paths(count: i32, paths: *const *const c_char) -> i32 {
    if paths.is_null() || !(1..=64).contains(&count) {
        return 0;
    }
    let mut uris = vec![null_mut(); count as usize + 1];
    let mut valid = true;
    for i in 0..count as usize {
        if (*paths.add(i)).is_null() {
            valid = false;
            break;
        }
        uris[i] = g_filename_to_uri(*paths.add(i), null(), null_mut());
        if uris[i].is_null() {
            valid = false;
            break;
        }
    }
    let mut success = false;
    if valid {
        let bus = g_bus_get_sync(G_BUS_TYPE_SESSION, null_mut(), null_mut());
        if !bus.is_null() {
            let args = g_variant_new(
                b"(^ass)\0".as_ptr().cast(),
                uris.as_ptr(),
                b"\0".as_ptr().cast::<c_char>(),
            );
            let unit = g_variant_type_new(b"()\0".as_ptr().cast());
            let result = g_dbus_connection_call_sync(
                bus,
                b"org.freedesktop.FileManager1\0".as_ptr().cast(),
                b"/org/freedesktop/FileManager1\0".as_ptr().cast(),
                b"org.freedesktop.FileManager1\0".as_ptr().cast(),
                b"ShowItems\0".as_ptr().cast(),
                args,
                unit,
                G_DBUS_CALL_FLAGS_NONE,
                3000,
                null_mut(),
                null_mut(),
            );
            g_variant_type_free(unit);
            success = !result.is_null();
            if success {
                g_variant_unref(result);
            }
            g_object_unref(bus.cast());
        }
    }
    for uri in uris {
        g_free(uri.cast());
    }
    success as i32
}

#[no_mangle]
pub unsafe extern "C" fn sp_theme() -> i32 {
    let settings = gtk_settings_get_default();
    if settings.is_null() {
        return -1;
    }
    let mut dark: gboolean = 0;
    let mut name: *mut c_char = null_mut();
    g_object_get(
        settings.cast(),
        b"gtk-application-prefer-dark-theme\0"
            .as_ptr()
            .cast::<c_char>(),
        &mut dark,
        b"gtk-theme-name\0".as_ptr().cast::<c_char>(),
        &mut name,
        null::<c_char>(),
    );
    if !name.is_null() {
        let lower = g_ascii_strdown(name, -1);
        if !lower.is_null() {
            if !libc::strstr(lower, b"dark\0".as_ptr().cast()).is_null() {
                dark = 1;
            }
            g_free(lower.cast());
        }
        g_free(name.cast());
    }
    (dark != 0) as i32
}

unsafe extern "C" fn cancel_dialog(_: *mut GtkWidget, dialog: *mut GtkDialog) {
    gtk_dialog_response(dialog, GTK_RESPONSE_CANCEL);
}
unsafe fn run_dialog(dialog: *mut GtkWidget, owner: *mut SharpiteWindow) -> i32 {
    g_signal_connect_object(
        (*owner).window.cast(),
        b"destroy\0".as_ptr().cast(),
        Some(std::mem::transmute::<
            unsafe extern "C" fn(*mut GtkWidget, *mut GtkDialog),
            unsafe extern "C" fn(),
        >(cancel_dialog)),
        dialog.cast(),
        0,
    );
    gtk_dialog_run(dialog.cast())
}

unsafe extern "C" fn cancel_native_picker(_: *mut GtkWidget, dialog: *mut GtkNativeDialog) {
    gtk_native_dialog_hide(dialog);
    // Hiding the native chooser cancels any remote request without emitting a response.
    // The response also releases the caller waiting in gtk_native_dialog_run.
    g_signal_emit_by_name(dialog.cast(), c"response".as_ptr(), GTK_RESPONSE_CANCEL);
}

unsafe fn run_native_picker(dialog: *mut GtkNativeDialog, owner: *mut GtkWidget) -> i32 {
    g_object_ref(owner.cast());
    let cancel = g_signal_connect_object(
        owner.cast(),
        c"destroy".as_ptr(),
        Some(std::mem::transmute::<
            unsafe extern "C" fn(*mut GtkWidget, *mut GtkNativeDialog),
            unsafe extern "C" fn(),
        >(cancel_native_picker)),
        dialog.cast(),
        0,
    );
    let result = gtk_native_dialog_run(dialog);
    if g_signal_handler_is_connected(owner.cast(), cancel) != 0 {
        g_signal_handler_disconnect(owner.cast(), cancel);
    }
    g_object_unref(owner.cast());
    result
}
#[no_mangle]
pub unsafe extern "C" fn sp_alert(id: i32, title: *const c_char, body: *const c_char) {
    show_message(id, title, body, GTK_MESSAGE_INFO, false);
}

#[no_mangle]
pub unsafe extern "C" fn sp_message_with_severity(
    id: i32,
    title: *const c_char,
    body: *const c_char,
    confirm: i32,
    severity: i32,
) -> i32 {
    let style = match severity {
        0 => GTK_MESSAGE_INFO,
        1 => GTK_MESSAGE_WARNING,
        2 => GTK_MESSAGE_ERROR,
        _ => return -1,
    };
    if !matches!(confirm, 0 | 1) {
        return -1;
    }
    show_message(id, title, body, style, confirm != 0).map_or(-1, i32::from)
}

unsafe fn show_message(
    id: i32,
    title: *const c_char,
    body: *const c_char,
    style: GtkMessageType,
    confirm: bool,
) -> Option<bool> {
    let w = lookup(id);
    if w.is_null() || QUITTING != 0 {
        return None;
    }
    let empty = b"\0".as_ptr().cast::<c_char>();
    let dialog = gtk_message_dialog_new(
        (*w).window.cast(),
        GTK_DIALOG_MODAL,
        style,
        if confirm { GTK_BUTTONS_OK_CANCEL } else { GTK_BUTTONS_OK },
        b"%s\0".as_ptr().cast(),
        if body.is_null() { empty } else { body },
    );
    gtk_window_set_title(dialog.cast(), if title.is_null() { empty } else { title });
    let result = run_dialog(dialog, w);
    gtk_widget_destroy(dialog);
    Some(result == GTK_RESPONSE_OK)
}
#[no_mangle]
pub unsafe extern "C" fn sp_pick_file(id: i32, ctx: *mut std::ffi::c_void, reply: sp_reply_fn) {
    sp_dialog_ex(
        id,
        SP_OPEN_FILE,
        b"Open\0".as_ptr().cast(),
        null(),
        null(),
        null(),
        ctx,
        reply,
    );
}
#[no_mangle]
pub unsafe extern "C" fn sp_dialog(
    id: i32,
    kind: i32,
    title: *const c_char,
    text: *const c_char,
    ctx: *mut std::ffi::c_void,
    reply: sp_reply_fn,
) {
    sp_dialog_ex(id, kind, title, text, null(), null(), ctx, reply);
}
#[no_mangle]
pub unsafe extern "C" fn sp_dialog_ex(
    id: i32,
    kind: i32,
    title: *const c_char,
    text: *const c_char,
    directory: *const c_char,
    extensions: *const c_char,
    ctx: *mut std::ffi::c_void,
    reply: sp_reply_fn,
) {
    show_file_dialog(
        id,
        kind,
        title,
        text,
        directory,
        extensions,
        &[],
        ctx,
        reply,
    );
}

#[no_mangle]
pub unsafe extern "C" fn sp_dialog_named_filters(
    id: i32,
    kind: i32,
    title: *const c_char,
    text: *const c_char,
    directory: *const c_char,
    groups: *const c_char,
    ctx: *mut std::ffi::c_void,
    reply: sp_reply_fn,
) {
    let Some(reply) = reply else { return };
    if groups.is_null() || !matches!(kind, SP_OPEN_FILE | SP_OPEN_FILES | SP_SAVE_FILE) {
        reply(ctx, 500, null(), null(), 0);
        return;
    }
    let Some(filters) = parse_named_filters(CStr::from_ptr(groups)) else {
        reply(ctx, 500, null(), null(), 0);
        return;
    };
    show_file_dialog(
        id,
        kind,
        title,
        text,
        directory,
        null(),
        &filters,
        ctx,
        Some(reply),
    );
}

unsafe fn add_chooser_filter(
    chooser: *mut GtkFileChooser,
    name: *const c_char,
    extensions: &[u8],
) -> *mut GtkFileFilter {
    let filter = gtk_file_filter_new();
    for extension in extensions
        .split(|&byte| byte == b',')
        .filter(|part| !part.is_empty())
    {
        let mut pattern = b"*.".to_vec();
        for &c in extension {
            if c.is_ascii_alphabetic() {
                pattern.extend_from_slice(&[
                    b'[',
                    c.to_ascii_lowercase(),
                    c.to_ascii_uppercase(),
                    b']',
                ]);
            } else {
                pattern.push(c);
            }
        }
        pattern.push(0);
        gtk_file_filter_add_pattern(filter, pattern.as_ptr().cast());
    }
    gtk_file_filter_set_name(filter, name);
    gtk_file_chooser_add_filter(chooser, filter);
    filter
}

unsafe fn set_chooser_filters(
    chooser: *mut GtkFileChooser,
    extensions: *const c_char,
    groups: &[NamedFilter<'_>],
) {
    if !extensions.is_null() && *extensions != 0 {
        add_chooser_filter(chooser, extensions, CStr::from_ptr(extensions).to_bytes());
    }
    for (index, group) in groups.iter().enumerate() {
        let mut name = group.name.as_bytes().to_vec();
        name.push(0);
        let filter = add_chooser_filter(chooser, name.as_ptr().cast(), group.extensions.as_bytes());
        if index == 0 {
            gtk_file_chooser_set_filter(chooser, filter);
        }
    }
}

unsafe fn show_file_dialog(
    id: i32,
    kind: i32,
    title: *const c_char,
    text: *const c_char,
    directory: *const c_char,
    extensions: *const c_char,
    groups: &[NamedFilter<'_>],
    ctx: *mut std::ffi::c_void,
    reply: sp_reply_fn,
) {
    let Some(reply) = reply else { return };
    let w = lookup(id);
    if w.is_null() || QUITTING != 0 {
        reply(ctx, 500, null(), null(), 0);
        return;
    }
    let empty = b"\0".as_ptr().cast::<c_char>();
    let title = if title.is_null() { empty } else { title };
    if kind == SP_CONFIRM {
        let accepted = show_message(id, title, text, GTK_MESSAGE_QUESTION, true);
        reply(
            ctx,
            if accepted == Some(true) { 200 } else { 204 },
            null(),
            null(),
            0,
        );
        return;
    }
    if !(SP_OPEN_FILES..=SP_OPEN_FOLDERS).contains(&kind) {
        reply(ctx, 500, null(), null(), 0);
        return;
    }
    let folders = kind == SP_OPEN_FOLDER || kind == SP_OPEN_FOLDERS;
    let action = if folders {
        GTK_FILE_CHOOSER_ACTION_SELECT_FOLDER
    } else if kind == SP_SAVE_FILE {
        GTK_FILE_CHOOSER_ACTION_SAVE
    } else {
        GTK_FILE_CHOOSER_ACTION_OPEN
    };
    let accept = if kind == SP_SAVE_FILE {
        c"Save"
    } else {
        c"Open"
    };
    let owner = (*w).window.cast::<GtkWidget>();
    let flatpak = std::path::Path::new("/.flatpak-info").is_file();
    // GtkFileChooserNative uses the desktop portal when GTK detects the sandbox.
    // Keep the normal GTK dialog for existing applications outside Flatpak.
    let (widget, native, chooser) = if flatpak {
        let native = gtk_file_chooser_native_new(
            title,
            owner.cast(),
            action,
            accept.as_ptr(),
            c"Cancel".as_ptr(),
        );
        (
            null_mut(),
            native.cast::<GtkNativeDialog>(),
            native.cast::<GtkFileChooser>(),
        )
    } else {
        let widget = gtk_file_chooser_dialog_new(
            title,
            owner.cast(),
            action,
            c"Cancel".as_ptr(),
            GTK_RESPONSE_CANCEL,
            accept.as_ptr(),
            GTK_RESPONSE_ACCEPT,
            null::<c_char>(),
        );
        (widget, null_mut(), widget.cast::<GtkFileChooser>())
    };
    if chooser.is_null() {
        reply(ctx, 500, null(), null(), 0);
        return;
    }
    if !directory.is_null() && *directory != 0 {
        let folder = g_filename_from_utf8(directory, -1, null_mut(), null_mut(), null_mut());
        if !folder.is_null() && g_file_test(folder, G_FILE_TEST_IS_DIR) != 0 {
            gtk_file_chooser_set_current_folder(chooser, folder);
        }
        g_free(folder.cast());
    }
    if !folders {
        set_chooser_filters(chooser, extensions, groups);
    }
    if kind == SP_OPEN_FILES || kind == SP_OPEN_FOLDERS {
        gtk_file_chooser_set_select_multiple(chooser, 1);
    }
    if kind == SP_SAVE_FILE {
        gtk_file_chooser_set_do_overwrite_confirmation(chooser, 1);
        if !text.is_null() && *text != 0 {
            gtk_file_chooser_set_current_name(chooser, text);
        }
    }
    let response = if flatpak {
        run_native_picker(native, owner)
    } else {
        run_dialog(widget, w)
    };
    if response == GTK_RESPONSE_ACCEPT {
        let paths = gtk_file_chooser_get_filenames(chooser);
        let mut current = paths;
        if paths.is_null() {
            reply(ctx, 500, null(), null(), 0);
        }
        while !current.is_null() {
            let utf8 = g_filename_to_utf8(
                (*current).data.cast(),
                -1,
                null_mut(),
                null_mut(),
                null_mut(),
            );
            if utf8.is_null() {
                reply(ctx, 500, null(), null(), 0);
            } else {
                reply(
                    ctx,
                    200,
                    b"text/plain\0".as_ptr().cast(),
                    utf8.cast(),
                    libc::strlen(utf8) as i32,
                );
                g_free(utf8.cast());
            }
            current = (*current).next;
        }
        g_slist_free_full(paths, Some(g_free));
    } else {
        reply(ctx, 204, null(), null(), 0);
    }
    if flatpak {
        gtk_native_dialog_destroy(native);
        g_object_unref(native.cast());
    } else {
        gtk_widget_destroy(widget);
    }
}
