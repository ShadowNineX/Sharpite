//! Native message dialogs for the private GTK 4 UI host.
use crate::{
    gtk::*,
    host::{dialog_parent, DialogParent},
};
use std::{
    cell::Cell,
    ffi::c_char,
    ptr::{null_mut, NonNull},
};

struct Dialog(NonNull<GtkWindow>);

impl Drop for Dialog {
    fn drop(&mut self) {
        unsafe {
            gtk_window_destroy(self.0.as_ptr());
            g_object_unref(self.0.as_ptr().cast());
        }
    }
}

struct Modal {
    parent: DialogParent,
    main_loop: NonNull<GMainLoop>,
    timer: Cell<u32>,
    accepted: Cell<Option<bool>>,
}

impl Modal {
    fn resolve(&self, accepted: bool) {
        if self.accepted.get().is_none() {
            self.accepted.set(Some(accepted));
            unsafe { g_main_loop_quit(self.main_loop.as_ptr()) };
        }
    }
}

impl Drop for Modal {
    fn drop(&mut self) {
        unsafe {
            if self.timer.get() != 0 {
                g_source_remove(self.timer.get());
            }
            g_main_loop_unref(self.main_loop.as_ptr());
        }
    }
}

unsafe extern "C" fn response(_: *mut GtkDialog, id: i32, data: gpointer) {
    let modal = &*data.cast::<Modal>();
    modal.resolve(id == GTK_RESPONSE_OK && modal.parent.with_window(|_| ()).is_some());
}

unsafe extern "C" fn unmapped(_: *mut GtkWidget, data: gpointer) {
    (&*data.cast::<Modal>()).resolve(false);
}

unsafe extern "C" fn watch_parent(data: gpointer) -> gboolean {
    let modal = &*data.cast::<Modal>();
    if modal.parent.with_window(|_| ()).is_some() {
        return 1;
    }
    modal.timer.set(0);
    modal.resolve(false);
    0
}

unsafe fn run(dialog: &Dialog, parent: DialogParent) -> Option<bool> {
    let modal = Modal {
        parent,
        main_loop: NonNull::new(g_main_loop_new(null_mut(), 0))?,
        timer: Cell::new(0),
        accepted: Cell::new(None),
    };
    // GTK emits both signals on this thread. Disconnect before the stack state goes away.
    let data = (&modal as *const Modal).cast_mut().cast();
    let widget = dialog.0.as_ptr();
    let response_handler = g_signal_connect_data(
        widget.cast(),
        c"response".as_ptr(),
        Some(std::mem::transmute::<
            unsafe extern "C" fn(*mut GtkDialog, i32, gpointer),
            unsafe extern "C" fn(),
        >(response)),
        data,
        None,
        0,
    );
    if response_handler == 0 {
        return None;
    }
    let unmap_handler = g_signal_connect_data(
        widget.cast(),
        c"unmap".as_ptr(),
        Some(std::mem::transmute::<
            unsafe extern "C" fn(*mut GtkWidget, gpointer),
            unsafe extern "C" fn(),
        >(unmapped)),
        data,
        None,
        0,
    );
    if unmap_handler == 0 {
        g_signal_handler_disconnect(widget.cast(), response_handler);
        return None;
    }
    // A close or quit accepted inside a host callback can defer its teardown
    // until that callback returns. Observe the decision from this nested loop.
    modal.timer.set(g_timeout_add(50, Some(watch_parent), data));
    gtk_window_present(widget);
    if modal.accepted.get().is_none() {
        g_main_loop_run(modal.main_loop.as_ptr());
    }
    g_signal_handler_disconnect(widget.cast(), unmap_handler);
    g_signal_handler_disconnect(widget.cast(), response_handler);
    modal.accepted.get()
}

unsafe fn show(
    id: i32,
    title: *const c_char,
    body: *const c_char,
    buttons: GtkButtonsType,
    severity: GtkMessageType,
) -> Option<bool> {
    let parent = dialog_parent(id)?;
    let empty = c"".as_ptr();
    let title = if title.is_null() { empty } else { title };
    let body = if body.is_null() { empty } else { body };
    let dialog = parent.with_window(|window| {
        let widget = gtk_message_dialog_new(
            window.as_ptr(),
            GTK_DIALOG_MODAL | GTK_DIALOG_DESTROY_WITH_PARENT,
            severity,
            buttons,
            c"%s".as_ptr(),
            body,
        );
        let widget = NonNull::new(widget.cast::<GtkWindow>())?;
        g_object_ref(widget.as_ptr().cast());
        gtk_window_set_title(widget.as_ptr(), title);
        Some(Dialog(widget))
    })??;
    run(&dialog, parent)
}

#[no_mangle]
pub unsafe extern "C" fn sp_alert(id: i32, title: *const c_char, body: *const c_char) {
    let _ = show(id, title, body, GTK_BUTTONS_OK, GTK_MESSAGE_INFO);
}

#[no_mangle]
pub unsafe extern "C" fn sp_message_with_severity(
    id: i32,
    title: *const c_char,
    body: *const c_char,
    confirm: i32,
    severity: i32,
) -> i32 {
    let buttons = match confirm {
        0 => GTK_BUTTONS_OK,
        1 => GTK_BUTTONS_OK_CANCEL,
        _ => return -1,
    };
    let severity = match severity {
        0 => GTK_MESSAGE_INFO,
        1 => GTK_MESSAGE_WARNING,
        2 => GTK_MESSAGE_ERROR,
        _ => return -1,
    };
    show(id, title, body, buttons, severity).map_or(-1, i32::from)
}
