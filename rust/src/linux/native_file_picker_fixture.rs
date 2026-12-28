use super::*;

unsafe extern "C" fn close_owner(owner: gpointer) -> gboolean {
    gtk_widget_destroy(owner.cast());
    0
}

unsafe extern "C" fn expire_picker(dialog: gpointer) -> gboolean {
    gtk_native_dialog_hide(dialog.cast());
    g_signal_emit_by_name(dialog, c"response".as_ptr(), GTK_RESPONSE_DELETE_EVENT);
    0
}

#[test]
#[ignore = "requires an isolated X11 or Wayland desktop"]
fn native_file_picker_cancels_when_owner_is_destroyed() {
    assert_eq!(
        std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
        Ok("1")
    );
    unsafe {
        assert_ne!(gtk_init_check(null_mut(), null_mut()), 0);
        let owner = gtk_window_new(GTK_WINDOW_TOPLEVEL);
        g_object_ref(owner.cast());
        gtk_widget_show(owner);
        let dialog = gtk_file_chooser_native_new(
            c"Sharpite native file picker".as_ptr(),
            owner.cast(),
            GTK_FILE_CHOOSER_ACTION_OPEN,
            c"Open".as_ptr(),
            c"Cancel".as_ptr(),
        )
        .cast::<GtkNativeDialog>();
        assert!(!dialog.is_null());

        let close = g_idle_add(Some(close_owner), owner.cast());
        let timeout = g_timeout_add_seconds(5, Some(expire_picker), dialog.cast());
        let response = run_native_picker(dialog, owner);
        for source in [close, timeout] {
            if !g_main_context_find_source_by_id(null_mut(), source).is_null() {
                g_source_remove(source);
            }
        }
        assert_eq!(gtk_native_dialog_get_visible(dialog), 0);
        gtk_native_dialog_destroy(dialog);
        g_object_unref(dialog.cast());
        gtk_widget_destroy(owner);
        g_object_unref(owner.cast());
        assert_eq!(response, GTK_RESPONSE_CANCEL);
    }
}

unsafe fn check_filter(filter: *mut GtkFileFilter, name: &CStr, accepted: &CStr, rejected: &CStr) {
    assert!(!filter.is_null());
    assert_eq!(CStr::from_ptr(gtk_file_filter_get_name(filter)), name);
    for (filename, expected) in [(accepted, true), (rejected, false)] {
        let info = GtkFileFilterInfo {
            contains: GTK_FILE_FILTER_DISPLAY_NAME,
            display_name: filename.as_ptr(),
            ..Default::default()
        };
        assert_eq!(gtk_file_filter_filter(filter, &info) != 0, expected);
    }
}

#[test]
#[ignore = "requires an isolated X11 or Wayland desktop"]
fn named_file_filters_preserve_gtk_selection_and_legacy_patterns() {
    assert_eq!(
        std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
        Ok("1")
    );
    unsafe {
        assert_ne!(gtk_init_check(null_mut(), null_mut()), 0);
        let owner = gtk_window_new(GTK_WINDOW_TOPLEVEL);
        let groups = parse_named_filters(c"Documents 📄\tmd,txt\nArchives\tzip,7z").unwrap();
        for action in [GTK_FILE_CHOOSER_ACTION_OPEN, GTK_FILE_CHOOSER_ACTION_SAVE] {
            let widget = gtk_file_chooser_dialog_new(
                c"Sharpite named filters".as_ptr(),
                owner.cast(),
                action,
                c"Cancel".as_ptr(),
                GTK_RESPONSE_CANCEL,
                null::<c_char>(),
            );
            let native = gtk_file_chooser_native_new(
                c"Sharpite native named filters".as_ptr(),
                owner.cast(),
                action,
                null(),
                null(),
            );
            for chooser in [widget.cast::<GtkFileChooser>(), native.cast()] {
                assert!(!chooser.is_null());
                set_chooser_filters(chooser, null(), &groups);
                let filters = gtk_file_chooser_list_filters(chooser);
                assert_eq!(g_slist_length(filters), 2);
                let first = (*filters).data.cast::<GtkFileFilter>();
                let second = (*(*filters).next).data.cast::<GtkFileFilter>();
                assert_eq!(gtk_file_chooser_get_filter(chooser), first);
                check_filter(first, c"Documents 📄", c"draft.Md", c"draft.zip");
                check_filter(second, c"Archives", c"archive.ZiP", c"archive.zip.txt");
                gtk_file_chooser_set_filter(chooser, second);
                assert_eq!(gtk_file_chooser_get_filter(chooser), second);
                g_slist_free(filters);
            }
            gtk_widget_destroy(widget);
            gtk_native_dialog_destroy(native.cast());
            g_object_unref(native.cast());
        }

        let legacy = gtk_file_chooser_native_new(
            c"Sharpite legacy filter".as_ptr(),
            owner.cast(),
            GTK_FILE_CHOOSER_ACTION_OPEN,
            null(),
            null(),
        );
        set_chooser_filters(legacy.cast(), c"zip,jar".as_ptr(), &[]);
        let filter = gtk_file_chooser_get_filter(legacy.cast());
        check_filter(filter, c"zip,jar", c"legacy.JaR", c"legacy.jar.txt");
        gtk_native_dialog_destroy(legacy.cast());
        g_object_unref(legacy.cast());
        gtk_widget_destroy(owner);
    }
}
