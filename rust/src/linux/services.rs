use super::*;
use std::ffi::c_char;
use std::ptr::{null, null_mut};

#[cfg(test)]
#[path = "message_dialog_fixture.rs"]
mod message_dialog_fixture;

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
    let d = gtk_file_chooser_dialog_new(
        title,
        (*w).window.cast(),
        action,
        b"Cancel\0".as_ptr().cast(),
        GTK_RESPONSE_CANCEL,
        if kind == SP_SAVE_FILE {
            b"Save\0".as_ptr().cast::<c_char>()
        } else {
            b"Open\0".as_ptr().cast::<c_char>()
        },
        GTK_RESPONSE_ACCEPT,
        null::<c_char>(),
    );
    let chooser: *mut GtkFileChooser = d.cast();
    if !directory.is_null() && *directory != 0 {
        let folder = g_filename_from_utf8(directory, -1, null_mut(), null_mut(), null_mut());
        if !folder.is_null() && g_file_test(folder, G_FILE_TEST_IS_DIR) != 0 {
            gtk_file_chooser_set_current_folder(chooser, folder);
        }
        g_free(folder.cast());
    }
    if !folders && !extensions.is_null() && *extensions != 0 {
        let filter = gtk_file_filter_new();
        let parts = g_strsplit(extensions, b",\0".as_ptr().cast(), -1);
        let mut part = parts;
        while !(*part).is_null() {
            let extension = std::ffi::CStr::from_ptr(*part).to_bytes();
            if !extension.is_empty() {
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
            part = part.add(1);
        }
        g_strfreev(parts);
        gtk_file_filter_set_name(filter, extensions);
        gtk_file_chooser_add_filter(chooser, filter);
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
    if run_dialog(d, w) == GTK_RESPONSE_ACCEPT {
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
    gtk_widget_destroy(d);
}
