//! Named message buttons use the same owned GTK modal loop as legacy messages.
use super::*;

const FAILED: i32 = -1;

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

fn result(response: i32, buttons: &[i32]) -> i32 {
    match response {
        GTK_RESPONSE_CANCEL
        | GTK_RESPONSE_DELETE_EVENT
        | GTK_RESPONSE_CLOSE
        | GTK_RESPONSE_NONE => 0,
        GTK_RESPONSE_OK if buttons.contains(&response) => 1,
        GTK_RESPONSE_YES if buttons.contains(&response) => 2,
        GTK_RESPONSE_NO if buttons.contains(&response) => 3,
        _ => FAILED,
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
    let style = match severity {
        0 => GTK_MESSAGE_INFO,
        1 => GTK_MESSAGE_WARNING,
        2 => GTK_MESSAGE_ERROR,
        _ => return FAILED,
    };
    let Some((stock, buttons)) = button_set(set) else {
        return FAILED;
    };
    let owner = lookup(id);
    if owner.is_null() || QUITTING != 0 || title.is_null() || body.is_null() {
        return FAILED;
    }
    let labels = [first, second, third];
    let custom = labels.iter().any(|label| !label.is_null());
    if custom
        && (labels[..buttons.len()].iter().any(|label| {
            label.is_null() || CStr::from_ptr(*label).to_str().map_or(true, str::is_empty)
        }) || labels[buttons.len()..].iter().any(|label| !label.is_null()))
    {
        return FAILED;
    }

    let dialog = gtk_message_dialog_new(
        (*owner).window.cast(),
        GTK_DIALOG_MODAL,
        style,
        stock,
        c"%s".as_ptr(),
        body,
    );
    if dialog.is_null() {
        return FAILED;
    }
    // Keep the widget valid if the owner or dialog is destroyed during the modal loop.
    g_object_ref_sink(dialog.cast());
    gtk_window_set_title(dialog.cast(), title);
    let controls = dialog.cast::<GtkDialog>();
    if stock == GTK_BUTTONS_NONE {
        // GTK has no stock Yes/No/Cancel set. Use its standard translations and button order.
        for (caption, response) in [
            (c"_Cancel", GTK_RESPONSE_CANCEL),
            (c"_No", GTK_RESPONSE_NO),
            (c"_Yes", GTK_RESPONSE_YES),
        ] {
            gtk_dialog_add_button(
                controls,
                g_dgettext(c"gtk30".as_ptr(), caption.as_ptr()),
                response,
            );
        }
    }
    let ready = !custom
        || buttons.iter().zip(labels).all(|(&response, label)| {
            let button = gtk_dialog_get_widget_for_response(controls, response);
            if button.is_null() {
                return false;
            }
            gtk_button_set_use_underline(button.cast(), 0);
            gtk_button_set_label(button.cast(), label);
            true
        });
    let answer = if ready {
        result(run_dialog(dialog, owner), buttons)
    } else {
        FAILED
    };
    gtk_widget_destroy(dialog);
    g_object_unref(dialog.cast());
    answer
}
