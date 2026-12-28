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
