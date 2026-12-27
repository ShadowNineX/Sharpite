use std::cell::Cell;
use std::ffi::{c_char, CStr, CString};
use std::ptr::{null, null_mut};

use crate::gtk::*;

thread_local! {
    static BUS: Cell<*mut GDBusConnection> = const { Cell::new(null_mut()) };
}

unsafe fn connection() -> *mut GDBusConnection {
    let open = BUS.get();
    if !open.is_null() && g_dbus_connection_is_closed(open) == 0 {
        return open;
    }
    shutdown();
    let address = g_dbus_address_get_for_bus_sync(G_BUS_TYPE_SESSION, null_mut(), null_mut());
    if address.is_null() {
        return null_mut();
    }
    let bus = g_dbus_connection_new_for_address_sync(
        address,
        G_DBUS_CONNECTION_FLAGS_AUTHENTICATION_CLIENT
            | G_DBUS_CONNECTION_FLAGS_MESSAGE_BUS_CONNECTION,
        null_mut(),
        null_mut(),
        null_mut(),
    );
    g_free(address.cast());
    BUS.set(bus);
    bus
}

pub(super) unsafe fn shutdown() {
    let bus = BUS.replace(null_mut());
    if !bus.is_null() {
        g_dbus_connection_close_sync(bus, null_mut(), null_mut());
        g_object_unref(bus.cast());
    }
}

unsafe fn application_uri(desktop_file: *const c_char) -> Option<CString> {
    if desktop_file.is_null() {
        return None;
    }
    let file = CStr::from_ptr(desktop_file).to_str().ok()?;
    let name = file.strip_suffix(".desktop")?;
    if name.is_empty()
        || file.len() > 255
        || !name.as_bytes()[0].is_ascii_alphanumeric()
        || !name
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'-' | b'_'))
    {
        return None;
    }
    CString::new(format!("application://{file}")).ok()
}

unsafe fn update(uri: &CStr, properties: impl FnOnce(&mut GVariantBuilder)) -> i32 {
    let bus = connection();
    if bus.is_null() {
        return 0;
    }
    let dictionary = g_variant_type_new(c"a{sv}".as_ptr());
    let mut values: GVariantBuilder = std::mem::zeroed();
    g_variant_builder_init(&mut values, dictionary);
    properties(&mut values);
    let arguments = g_variant_new(
        c"(sa{sv})".as_ptr(),
        uri.as_ptr(),
        &mut values as *mut GVariantBuilder,
    );
    g_variant_type_free(dictionary);
    g_dbus_connection_emit_signal(
        bus,
        null(),
        c"/com/canonical/Unity/LauncherEntry".as_ptr(),
        c"com.canonical.Unity.LauncherEntry".as_ptr(),
        c"Update".as_ptr(),
        arguments,
        null_mut(),
    )
}

#[no_mangle]
pub unsafe extern "C" fn sp_linux_launcher_progress(
    desktop_file: *const c_char,
    percent: i32,
) -> i32 {
    let Some(uri) = application_uri(desktop_file) else {
        return 0;
    };
    if !(-1..=100).contains(&percent) {
        return 0;
    }
    update(&uri, |values| {
        g_variant_builder_add(
            values,
            c"{sv}".as_ptr(),
            c"progress".as_ptr(),
            g_variant_new_double(f64::from(percent.max(0)) / 100.0),
        );
        g_variant_builder_add(
            values,
            c"{sv}".as_ptr(),
            c"progress-visible".as_ptr(),
            g_variant_new_boolean((percent >= 0) as gboolean),
        );
    })
}

#[no_mangle]
pub unsafe extern "C" fn sp_linux_launcher_badge(desktop_file: *const c_char, count: i64) -> i32 {
    let Some(uri) = application_uri(desktop_file) else {
        return 0;
    };
    if count < 0 {
        return 0;
    }
    update(&uri, |values| {
        g_variant_builder_add(
            values,
            c"{sv}".as_ptr(),
            c"count".as_ptr(),
            g_variant_new_int64(count),
        );
        g_variant_builder_add(
            values,
            c"{sv}".as_ptr(),
            c"count-visible".as_ptr(),
            g_variant_new_boolean((count != 0) as gboolean),
        );
    })
}
