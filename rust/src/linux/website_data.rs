use super::*;

struct ClearRequest {
    ticket: i64,
    callback: unsafe extern "C" fn(i64, i32),
}

unsafe extern "C" fn cleared(source: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let request = Box::from_raw(data.cast::<ClearRequest>());
    let mut error: *mut GError = null_mut();
    let success = webkit_website_data_manager_clear_finish(source.cast(), result, &mut error);
    if !error.is_null() {
        g_error_free(error);
    }
    (request.callback)(
        request.ticket,
        if success != 0 {
            0
        } else {
            0x80004005u32 as i32
        },
    );
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_clear_all(
    id: i32,
    ticket: i64,
    callback: Option<unsafe extern "C" fn(i64, i32)>,
) -> i32 {
    let Some(callback) = callback else { return 0 };
    let window = lookup(id);
    if window.is_null() || (*window).view.is_null() {
        return 0;
    }
    let manager =
        webkit_web_context_get_website_data_manager(webkit_web_view_get_context((*window).view));
    if manager.is_null() {
        return 0;
    }
    let request = Box::into_raw(Box::new(ClearRequest { ticket, callback }));
    webkit_website_data_manager_clear(
        manager,
        WEBKIT_WEBSITE_DATA_ALL,
        0,
        null_mut(),
        Some(cleared),
        request.cast(),
    );
    1
}
