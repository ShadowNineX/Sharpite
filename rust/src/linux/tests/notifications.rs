//! A private freedesktop service for the generated managed consumer.
//! No desktop daemon or permission UI is contacted.
use crate::gtk::*;
use std::ffi::{c_char, CStr};
use std::ptr::{null, null_mut};

const SERVICE: &CStr = c"org.freedesktop.Notifications";
const PATH: &CStr = c"/org/freedesktop/Notifications";
const XML: &CStr = c"<node><interface name='org.freedesktop.Notifications'>
<method name='GetCapabilities'><arg type='as' direction='out'/></method>
<method name='Notify'>
    <arg type='s' direction='in'/><arg type='u' direction='in'/><arg type='s' direction='in'/>
    <arg type='s' direction='in'/><arg type='s' direction='in'/><arg type='as' direction='in'/>
    <arg type='a{sv}' direction='in'/><arg type='i' direction='in'/><arg type='u' direction='out'/>
</method>
<method name='CloseNotification'><arg type='u' direction='in'/></method>
<signal name='ActionInvoked'><arg type='u'/><arg type='s'/></signal>
</interface></node>";

unsafe fn field(args: *mut GVariant, index: usize) -> String {
    let child = g_variant_get_child_value(args, index as gsize);
    let value = CStr::from_ptr(g_variant_get_string(child, null_mut()))
        .to_str()
        .unwrap()
        .to_owned();
    g_variant_unref(child);
    value
}

unsafe extern "C" fn method(
    bus: *mut GDBusConnection,
    sender: *const c_char,
    _: *const c_char,
    _: *const c_char,
    name: *const c_char,
    args: *mut GVariant,
    call: *mut GDBusMethodInvocation,
    context: gpointer,
) {
    let count = &mut *context.cast::<u32>();
    match CStr::from_ptr(name).to_bytes() {
        b"GetCapabilities" => {
            let strings = [
                c"actions".as_ptr(),
                c"body".as_ptr(),
                c"body-markup".as_ptr(),
                null(),
            ];
            g_dbus_method_invocation_return_value(
                call,
                g_variant_new(c"(^as)".as_ptr(), strings.as_ptr()),
            );
        }
        b"Notify" => {
            let replace = g_variant_get_child_value(args, 1);
            let previous = g_variant_get_uint32(replace);
            g_variant_unref(replace);
            assert_eq!(field(args, 0), "Notification probe");
            let title = field(args, 3);
            if title == "Rejected" {
                g_dbus_method_invocation_return_dbus_error(
                    call,
                    c"org.sharpite.Error.Rejected".as_ptr(),
                    c"Rejected".as_ptr(),
                );
                return;
            }
            *count += 1;
            let number = *count;
            assert_eq!(previous, if number == 2 { 10 } else { 0 });
            let id = match number {
                1 => {
                    assert_eq!(title, "Initial");
                    10u32
                }
                2 => {
                    assert_eq!(title, "Replacement");
                    assert_eq!(field(args, 4), "&lt;test&gt; &amp; 消息");
                    let buttons = g_variant_get_child_value(args, 5);
                    assert_eq!(g_variant_n_children(buttons), 4);
                    assert_eq!(field(buttons, 2), "read");
                    assert_eq!(field(buttons, 3), "Mark as read");
                    g_variant_unref(buttons);
                    10
                }
                3 => {
                    assert_eq!(title, "Scheduled");
                    11
                }
                _ => panic!("unexpected delivery"),
            };
            g_dbus_method_invocation_return_value(call, g_variant_new(c"(u)".as_ptr(), id));
            if number >= 2 {
                let expected = if number == 2 { c"read" } else { c"default" };
                for action in [c"unknown", expected] {
                    assert_ne!(
                        g_dbus_connection_emit_signal(
                            bus,
                            sender,
                            PATH.as_ptr(),
                            SERVICE.as_ptr(),
                            c"ActionInvoked".as_ptr(),
                            g_variant_new(c"(us)".as_ptr(), id, action.as_ptr()),
                            null_mut()
                        ),
                        0
                    );
                }
            }
        }
        b"CloseNotification" => {
            let mut id = 0u32;
            g_variant_get(args, c"(u)".as_ptr(), &mut id);
            assert!(id == 10 || id == 11);
            g_dbus_method_invocation_return_value(call, null_mut());
            if id == 11 && *count == 3 {
                println!("PASS: server received scheduled notification and close");
            }
        }
        _ => panic!("unexpected method"),
    }
}

pub(super) unsafe fn run() -> i32 {
    let expected = std::env::var("SHARPITE_NOTIFICATION_TEST_BUS").unwrap();
    assert!(!expected.is_empty() && std::env::var("DBUS_SESSION_BUS_ADDRESS").unwrap() == expected);
    let bus = g_bus_get_sync(G_BUS_TYPE_SESSION, null_mut(), null_mut());
    assert!(!bus.is_null());
    let info = g_dbus_node_info_new_for_xml(XML.as_ptr(), null_mut());
    assert!(!info.is_null());
    let table = GDBusInterfaceVTable {
        method_call: Some(method),
        get_property: None,
        set_property: None,
        padding: [null_mut(); 8],
    };
    let mut count = 0u32;
    assert_ne!(
        g_dbus_connection_register_object(
            bus,
            PATH.as_ptr(),
            g_dbus_node_info_lookup_interface(info, SERVICE.as_ptr()),
            &table,
            (&raw mut count).cast(),
            None,
            null_mut()
        ),
        0
    );
    let reply = g_dbus_connection_call_sync(
        bus,
        c"org.freedesktop.DBus".as_ptr(),
        c"/org/freedesktop/DBus".as_ptr(),
        c"org.freedesktop.DBus".as_ptr(),
        c"RequestName".as_ptr(),
        g_variant_new(c"(su)".as_ptr(), SERVICE.as_ptr(), 4u32),
        c"(u)".as_ptr().cast(),
        G_DBUS_CALL_FLAGS_NONE,
        3000,
        null_mut(),
        null_mut(),
    );
    assert!(!reply.is_null());
    let mut acquired = 0u32;
    g_variant_get(reply, c"(u)".as_ptr(), &mut acquired);
    g_variant_unref(reply);
    assert_eq!(acquired, 1);
    println!("Notification service ready");
    g_main_loop_run(g_main_loop_new(null_mut(), 0));
    0
}
