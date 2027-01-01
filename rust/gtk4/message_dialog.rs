//! Native message dialogs for the private GTK 4 UI host.
use crate::{
    gtk::*,
    host::{dialog_parent, DialogParent},
};
use std::{
    cell::Cell,
    ffi::{c_char, CStr},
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
    result: Cell<Option<i32>>,
}

impl Modal {
    fn resolve(&self, result: i32) {
        if self.result.get().is_none() {
            self.result.set(Some(result));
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
    modal.resolve(if modal.parent.with_window(|_| ()).is_some() {
        id
    } else {
        GTK_RESPONSE_CANCEL
    });
}

unsafe extern "C" fn unmapped(_: *mut GtkWidget, data: gpointer) {
    (&*data.cast::<Modal>()).resolve(GTK_RESPONSE_CANCEL);
}

unsafe extern "C" fn watch_parent(data: gpointer) -> gboolean {
    let modal = &*data.cast::<Modal>();
    if modal.parent.with_window(|_| ()).is_some() {
        return 1;
    }
    modal.timer.set(0);
    modal.resolve(GTK_RESPONSE_CANCEL);
    0
}

unsafe fn run(dialog: &Dialog, parent: DialogParent) -> Option<i32> {
    let modal = Modal {
        parent,
        main_loop: NonNull::new(g_main_loop_new(null_mut(), 0))?,
        timer: Cell::new(0),
        result: Cell::new(None),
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
    if modal.result.get().is_none() {
        g_main_loop_run(modal.main_loop.as_ptr());
    }
    g_signal_handler_disconnect(widget.cast(), unmap_handler);
    g_signal_handler_disconnect(widget.cast(), response_handler);
    modal.result.get()
}

unsafe fn create(
    parent: &DialogParent,
    title: *const c_char,
    body: *const c_char,
    buttons: GtkButtonsType,
    severity: GtkMessageType,
) -> Option<Dialog> {
    let empty = c"".as_ptr();
    let title = if title.is_null() { empty } else { title };
    let body = if body.is_null() { empty } else { body };
    parent.with_window(|window| {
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
    })?
}

fn message_style(severity: i32) -> Option<GtkMessageType> {
    match severity {
        0 => Some(GTK_MESSAGE_INFO),
        1 => Some(GTK_MESSAGE_WARNING),
        2 => Some(GTK_MESSAGE_ERROR),
        _ => None,
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_alert(id: i32, title: *const c_char, body: *const c_char) {
    let _ = sp_message_with_severity(id, title, body, 0, 0);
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
    let (Some(severity), Some(parent)) = (message_style(severity), dialog_parent(id)) else {
        return -1;
    };
    create(&parent, title, body, buttons, severity)
        .and_then(|dialog| run(&dialog, parent))
        .map_or(-1, |response| i32::from(response == GTK_RESPONSE_OK))
}

fn button_set(set: i32) -> Option<(GtkButtonsType, &'static [i32])> {
    match set {
        0 => Some((GTK_BUTTONS_OK, &[GTK_RESPONSE_OK])),
        1 => Some((
            GTK_BUTTONS_OK_CANCEL,
            &[GTK_RESPONSE_OK, GTK_RESPONSE_CANCEL],
        )),
        2 => Some((GTK_BUTTONS_YES_NO, &[GTK_RESPONSE_YES, GTK_RESPONSE_NO])),
        3 => Some((
            GTK_BUTTONS_NONE,
            &[GTK_RESPONSE_YES, GTK_RESPONSE_NO, GTK_RESPONSE_CANCEL],
        )),
        _ => None,
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_linux_message_buttons(
    id: i32,
    title: *const c_char,
    body: *const c_char,
    severity: i32,
    set: i32,
    first: *const c_char,
    second: *const c_char,
    third: *const c_char,
) -> i32 {
    let (Some(severity), Some((stock, buttons)), Some(parent)) =
        (message_style(severity), button_set(set), dialog_parent(id))
    else {
        return -1;
    };
    if title.is_null() || body.is_null() {
        return -1;
    }
    let captions = [first, second, third];
    let custom = captions.iter().any(|caption| !caption.is_null());
    if custom
        && (captions[..buttons.len()].iter().any(|caption| {
            caption.is_null()
                || CStr::from_ptr(*caption)
                    .to_str()
                    .map_or(true, str::is_empty)
        }) || captions[buttons.len()..]
            .iter()
            .any(|caption| !caption.is_null()))
    {
        return -1;
    }
    let Some(dialog) = create(&parent, title, body, stock, severity) else {
        return -1;
    };
    let controls = dialog.0.as_ptr().cast::<GtkDialog>();
    if stock == GTK_BUTTONS_NONE {
        // GTK has no stock Yes/No/Cancel set.
        for (caption, response) in [
            (c"_Cancel", GTK_RESPONSE_CANCEL),
            (c"_No", GTK_RESPONSE_NO),
            (c"_Yes", GTK_RESPONSE_YES),
        ] {
            gtk_dialog_add_button(
                controls,
                g_dgettext(c"gtk40".as_ptr(), caption.as_ptr()),
                response,
            );
        }
    }
    if custom {
        for (&response, caption) in buttons.iter().zip(captions) {
            let button = gtk_dialog_get_widget_for_response(controls, response);
            if button.is_null() {
                return -1;
            }
            gtk_button_set_use_underline(button.cast(), 0);
            gtk_button_set_label(button.cast(), caption);
        }
    }
    match run(&dialog, parent) {
        Some(
            GTK_RESPONSE_CANCEL
            | GTK_RESPONSE_DELETE_EVENT
            | GTK_RESPONSE_CLOSE
            | GTK_RESPONSE_NONE,
        ) => 0,
        Some(GTK_RESPONSE_OK) if buttons.contains(&GTK_RESPONSE_OK) => 1,
        Some(GTK_RESPONSE_YES) if buttons.contains(&GTK_RESPONSE_YES) => 2,
        Some(GTK_RESPONSE_NO) if buttons.contains(&GTK_RESPONSE_NO) => 3,
        _ => -1,
    }
}
