//! Isolated FileManager1 D-Bus service used by reveal-path integration tests.
use super::super::*;
use std::{
    ffi::{c_char, CString},
    ptr::{null, null_mut},
};
const DESCRIPTION:&std::ffi::CStr=c"<node><interface name='org.freedesktop.FileManager1'><method name='ShowItems'><arg type='as' direction='in'/><arg type='s' direction='in'/></method></interface></node>";
struct State {
    first: CString,
    second: CString,
    ready: CString,
    received: CString,
    info: *mut GDBusNodeInfo,
}
static mut VTABLE: GDBusInterfaceVTable = GDBusInterfaceVTable {
    method_call: Some(method),
    get_property: None,
    set_property: None,
    padding: [null_mut(); 8],
};
unsafe extern "C" fn method(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    parameters: *mut GVariant,
    invocation: *mut GDBusMethodInvocation,
    context: gpointer,
) {
    let state = &*(context.cast::<State>());
    let mut uris: *mut *mut c_char = null_mut();
    let mut startup: *const c_char = null();
    g_variant_get(parameters, c"(^as&s)".as_ptr(), &mut uris, &mut startup);
    let valid = !uris.is_null()
        && g_strv_length(uris) == 2
        && !startup.is_null()
        && *startup == 0
        && g_file_test(state.received.as_ptr(), G_FILE_TEST_EXISTS) == 0;
    if !valid {
        if !uris.is_null() {
            g_strfreev(uris);
        }
        g_dbus_method_invocation_return_error_literal(
            invocation,
            g_io_error_quark(),
            G_IO_ERROR_INVALID_ARGUMENT as i32,
            c"Expected exactly one batch of two distinct paths.".as_ptr(),
        );
        return;
    }
    let first = g_filename_from_uri(*uris, null_mut(), null_mut());
    let second = g_filename_from_uri(*uris.add(1), null_mut(), null_mut());
    let valid = g_strcmp0(first, state.first.as_ptr()) == 0
        && g_strcmp0(second, state.second.as_ptr()) == 0
        && g_file_set_contents(state.received.as_ptr(), c"ok".as_ptr(), -1, null_mut()) != 0;
    g_free(first.cast());
    g_free(second.cast());
    g_strfreev(uris);
    if !valid {
        g_dbus_method_invocation_return_error_literal(
            invocation,
            g_io_error_quark(),
            G_IO_ERROR_INVALID_ARGUMENT as i32,
            c"The selection did not match the two fixture filenames.".as_ptr(),
        );
        return;
    }
    g_dbus_method_invocation_return_value(invocation, null_mut());
}
unsafe extern "C" fn acquired(_: *mut GDBusConnection, _: *const c_char, context: gpointer) {
    let state = &*(context.cast::<State>());
    if g_file_set_contents(state.ready.as_ptr(), c"ok".as_ptr(), -1, null_mut()) == 0 {
        eprintln!("Could not mark the file manager ready.");
        std::process::exit(1);
    }
}
unsafe extern "C" fn connect_bus(bus: *mut GDBusConnection, _: *const c_char, context: gpointer) {
    let state = &*(context.cast::<State>());
    let iface =
        g_dbus_node_info_lookup_interface(state.info, c"org.freedesktop.FileManager1".as_ptr());
    if iface.is_null()
        || g_dbus_connection_register_object(
            bus,
            c"/org/freedesktop/FileManager1".as_ptr(),
            iface,
            &raw const VTABLE,
            context,
            None,
            null_mut(),
        ) == 0
    {
        eprintln!("Could not export FileManager1.");
        std::process::exit(1);
    }
}
unsafe extern "C" fn lost(_: *mut GDBusConnection, _: *const c_char, _: gpointer) {
    eprintln!("Could not own org.freedesktop.FileManager1 in the isolated D-Bus session.");
    std::process::exit(1);
}
pub(super) unsafe fn run(args: Vec<String>) -> i32 {
    if args.len() != 5 {
        return 2;
    }
    let Ok(first) = CString::new(args[1].as_str()) else {
        return 2;
    };
    let Ok(second) = CString::new(args[2].as_str()) else {
        return 2;
    };
    let Ok(ready) = CString::new(args[3].as_str()) else {
        return 2;
    };
    let Ok(received) = CString::new(args[4].as_str()) else {
        return 2;
    };
    let info = g_dbus_node_info_new_for_xml(DESCRIPTION.as_ptr(), null_mut());
    if info.is_null() {
        eprintln!("Could not parse FileManager1 interface.");
        return 1;
    }
    let mut state = State {
        first,
        second,
        ready,
        received,
        info,
    };
    let loop_ = g_main_loop_new(null_mut(), 0);
    let owner = g_bus_own_name(
        G_BUS_TYPE_SESSION,
        c"org.freedesktop.FileManager1".as_ptr(),
        G_BUS_NAME_OWNER_FLAGS_NONE,
        Some(connect_bus),
        Some(acquired),
        Some(lost),
        (&mut state as *mut State).cast(),
        None,
    );
    g_main_loop_run(loop_);
    g_bus_unown_name(owner);
    g_main_loop_unref(loop_);
    g_dbus_node_info_unref(info);
    0
}
