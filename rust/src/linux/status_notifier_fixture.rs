//! Runs against a private D-Bus session and a native Wayland GTK connection.
use super::*;
use std::sync::{mpsc, Mutex};
use std::time::{Duration, Instant};

static EVENTS_OBSERVED: Mutex<Vec<(i32, String)>> = Mutex::new(Vec::new());

unsafe extern "C" fn event(id: i32, kind: i32, value: *const c_char, _: *const c_char) -> i32 {
    if id == 0
        && matches!(
            kind,
            SP_TRAY_READY | SP_TRAY_LOST | SP_TRAY_ACTIVATED | SP_MENU
        )
    {
        let value = if value.is_null() {
            String::new()
        } else {
            CStr::from_ptr(value).to_string_lossy().into_owned()
        };
        EVENTS_OBSERVED.lock().unwrap().push((kind, value));
    }
    0
}

unsafe extern "C" fn asset(
    _: i32,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *mut c_void,
    _: sp_asset_reply_fn,
) {
}
unsafe extern "C" fn upload(_: i32, _: *const c_char, _: *mut c_void, _: sp_read_body_fn) -> i32 {
    0
}

const WATCHER_XML: &CStr = c"<node><interface name='org.kde.StatusNotifierWatcher'>
    <property name='IsStatusNotifierHostRegistered' type='b' access='read'/>
    <method name='RegisterStatusNotifierItem'><arg type='s'/></method>
    <signal name='StatusNotifierHostRegistered'/><signal name='StatusNotifierHostUnregistered'/>
</interface></node>";
const UPDATED_TOOLTIP: &CStr = c"Updated tray tooltip <sample> & sync";

#[derive(Default)]
struct Watcher {
    host: Cell<bool>,
    item_owner: RefCell<Option<CString>>,
    registrations: Cell<usize>,
    updates: Cell<usize>,
    tooltip_updates: Cell<usize>,
    reject_registration: Cell<bool>,
}

unsafe extern "C" fn watch_call(
    _: *mut GDBusConnection,
    sender: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    parameters: *mut GVariant,
    reply: *mut GDBusMethodInvocation,
    data: gpointer,
) {
    let watcher = &*data.cast::<Watcher>();
    if watcher.reject_registration.replace(false) {
        g_dbus_method_invocation_return_dbus_error(
            reply,
            c"org.freedesktop.DBus.Error.UnknownObject".as_ptr(),
            c"Watcher is starting".as_ptr(),
        );
        return;
    }
    let path = Variant::child(parameters, 0);
    if CStr::from_ptr(g_variant_get_string(path.0, null_mut())) != ITEM_PATH {
        g_dbus_method_invocation_return_dbus_error(
            reply,
            c"org.kde.StatusNotifierWatcher.InvalidPath".as_ptr(),
            c"Unexpected item path".as_ptr(),
        );
        return;
    }
    *watcher.item_owner.borrow_mut() = Some(CStr::from_ptr(sender).to_owned());
    watcher.registrations.set(watcher.registrations.get() + 1);
    g_dbus_method_invocation_return_value(reply, null_mut());
}

unsafe extern "C" fn watch_get(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *mut *mut GError,
    data: gpointer,
) -> *mut GVariant {
    let watcher = &*data.cast::<Watcher>();
    g_variant_new_boolean(watcher.host.get() as i32)
}

static mut WATCH_VTABLE: GDBusInterfaceVTable = GDBusInterfaceVTable {
    method_call: Some(watch_call),
    get_property: Some(watch_get),
    set_property: None,
    padding: [null_mut(); 8],
};

unsafe extern "C" fn updated(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *mut GVariant,
    data: gpointer,
) {
    let updates = &*data.cast::<Cell<usize>>();
    updates.set(updates.get() + 1);
}

enum Request {
    Tooltip,
    Replace,
    DisableActivation,
    AssertPendingWithHost,
    Quit,
}

struct Host {
    context: *mut GMainContext,
    bus: *mut GDBusConnection,
    watcher: Box<Watcher>,
    object: u32,
}

impl Host {
    unsafe fn open() -> Self {
        let context = g_main_context_new();
        g_main_context_push_thread_default(context);
        let address = g_dbus_address_get_for_bus_sync(G_BUS_TYPE_SESSION, null_mut(), null_mut());
        assert!(!address.is_null());
        let bus = g_dbus_connection_new_for_address_sync(
            address,
            G_DBUS_CONNECTION_FLAGS_AUTHENTICATION_CLIENT
                | G_DBUS_CONNECTION_FLAGS_MESSAGE_BUS_CONNECTION,
            null_mut(),
            null_mut(),
            null_mut(),
        );
        g_free(address.cast());
        assert!(!bus.is_null());
        g_dbus_connection_set_exit_on_close(bus, 0);
        let watcher = Box::<Watcher>::default();
        let xml = g_dbus_node_info_new_for_xml(WATCHER_XML.as_ptr(), null_mut());
        assert!(!xml.is_null());
        let info = g_dbus_node_info_lookup_interface(xml, WATCHER.as_ptr());
        let object = g_dbus_connection_register_object(
            bus,
            WATCHER_PATH.as_ptr(),
            info,
            &raw const WATCH_VTABLE,
            (&*watcher as *const Watcher).cast_mut().cast(),
            None,
            null_mut(),
        );
        g_dbus_node_info_unref(xml);
        assert_ne!(object, 0);
        Self {
            context,
            bus,
            watcher,
            object,
        }
    }

    unsafe fn call(
        &self,
        destination: &CStr,
        path: &CStr,
        interface: &CStr,
        method: &CStr,
        args: *mut GVariant,
    ) -> Variant {
        Variant(g_dbus_connection_call_sync(
            self.bus,
            destination.as_ptr(),
            path.as_ptr(),
            interface.as_ptr(),
            method.as_ptr(),
            args,
            null(),
            G_DBUS_CALL_FLAGS_NO_AUTO_START,
            TIMEOUT_MS,
            null_mut(),
            null_mut(),
        ))
    }

    unsafe fn name(&self, claimed: bool) {
        let args = if claimed {
            tuple(&[
                g_variant_new_string(WATCHER.as_ptr()),
                g_variant_new_uint32(4),
            ])
        } else {
            tuple(&[g_variant_new_string(WATCHER.as_ptr())])
        };
        let reply = self.call(
            c"org.freedesktop.DBus",
            c"/org/freedesktop/DBus",
            c"org.freedesktop.DBus",
            if claimed {
                c"RequestName"
            } else {
                c"ReleaseName"
            },
            args,
        );
        assert!(!reply.0.is_null());
        assert_eq!(g_variant_get_uint32(Variant::child(reply.0, 0).0), 1);
    }

    unsafe fn set_host(&self, registered: bool) {
        self.watcher.host.set(registered);
        emit_signal(
            self.bus,
            WATCHER_PATH,
            WATCHER,
            if registered {
                c"StatusNotifierHostRegistered"
            } else {
                c"StatusNotifierHostUnregistered"
            },
            null_mut(),
        );
    }

    unsafe fn wait(&self, expected: impl Fn() -> bool) {
        let deadline = Instant::now() + Duration::from_secs(8);
        while !expected() {
            while g_main_context_iteration(self.context, 0) != 0 {}
            assert!(
                Instant::now() < deadline,
                "timed out waiting for tray fixture"
            );
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    unsafe fn wait_ack(&self, ack: &mpsc::Receiver<()>) {
        self.wait(|| match ack.try_recv() {
            Ok(()) => true,
            Err(mpsc::TryRecvError::Empty) => false,
            Err(mpsc::TryRecvError::Disconnected) => panic!("tray fixture disconnected"),
        });
    }

    fn destination(&self) -> CString {
        self.watcher
            .item_owner
            .borrow()
            .clone()
            .expect("item registered")
    }

    unsafe fn property(&self, path: &CStr, interface: &CStr, property: &CStr) -> Variant {
        let reply = self.call(
            &self.destination(),
            path,
            PROPERTIES,
            c"Get",
            tuple(&[
                g_variant_new_string(interface.as_ptr()),
                g_variant_new_string(property.as_ptr()),
            ]),
        );
        assert!(!reply.0.is_null(), "missing property {property:?}");
        Variant(g_variant_get_variant(Variant::child(reply.0, 0).0))
    }

    unsafe fn layout(&self) -> (u32, Variant) {
        let reply = self.call(
            &self.destination(),
            dbus_menu::PATH,
            dbus_menu::INTERFACE,
            c"GetLayout",
            tuple(&[
                g_variant_new_int32(0),
                g_variant_new_int32(-1),
                array(c"s", &[]),
            ]),
        );
        assert!(!reply.0.is_null());
        (
            g_variant_get_uint32(Variant::child(reply.0, 0).0),
            Variant::child(reply.0, 1),
        )
    }

    unsafe fn click(&self, id: i32) {
        let reply = self.call(
            &self.destination(),
            dbus_menu::PATH,
            dbus_menu::INTERFACE,
            c"Event",
            tuple(&[
                g_variant_new_int32(id),
                g_variant_new_string(c"clicked".as_ptr()),
                g_variant_new_variant(g_variant_new_int32(0)),
                g_variant_new_uint32(0),
            ]),
        );
        assert!(!reply.0.is_null());
    }
}

impl Drop for Host {
    fn drop(&mut self) {
        unsafe {
            g_dbus_connection_unregister_object(self.bus, self.object);
            g_dbus_connection_close_sync(self.bus, null_mut(), null_mut());
            g_object_unref(self.bus.cast());
            g_main_context_pop_thread_default(self.context);
            g_main_context_unref(self.context);
        }
    }
}

fn times(kind: i32, value: &str) -> usize {
    EVENTS_OBSERVED
        .lock()
        .unwrap()
        .iter()
        .filter(|(event, text)| *event == kind && text == value)
        .count()
}

unsafe fn child(parent: &Variant, ordinal: usize) -> Variant {
    let children = Variant::child(parent.0, 2);
    Variant(g_variant_get_variant(Variant::child(children.0, ordinal).0))
}

unsafe fn check_property(item: &Variant, key: &CStr) -> Variant {
    let entries = Variant::child(item.0, 1);
    let value = Variant(g_variant_lookup_value(entries.0, key.as_ptr(), null()));
    assert!(!value.0.is_null(), "missing menu item property {key:?}");
    value
}

unsafe fn fixture(requests: mpsc::Sender<Request>, ack: mpsc::Receiver<()>) {
    let first = Host::open();
    first.watcher.reject_registration.set(true);
    first.name(true);
    first.wait(|| first.watcher.registrations.get() == 1);
    assert_eq!(times(SP_TRAY_READY, ""), 0);
    let tooltip = first.property(ITEM_PATH, ITEM, c"ToolTip");
    assert_eq!(
        CStr::from_ptr(g_variant_get_string(
            Variant::child(tooltip.0, 2).0,
            null_mut()
        )),
        c"Tray fixture"
    );
    let pixmaps = first.property(ITEM_PATH, ITEM, c"IconPixmap");
    let image = Variant::child(pixmaps.0, 0);
    let rgba = Variant::child(image.0, 2);
    let mut size = 0;
    let bytes = g_variant_get_fixed_array(rgba.0, &mut size, 1).cast::<u8>();
    assert_eq!(
        std::slice::from_raw_parts(bytes, size as usize),
        &[0xff, 0x12, 0x34, 0x56]
    );
    assert_eq!(
        g_variant_get_boolean(first.property(ITEM_PATH, ITEM, c"ItemIsMenu").0),
        0
    );
    first.set_host(true);
    first.wait(|| times(SP_TRAY_READY, "") == 1);

    let (version, root) = first.layout();
    let tooltip_subscription = g_dbus_connection_signal_subscribe(
        first.bus,
        first.destination().as_ptr(),
        ITEM.as_ptr(),
        c"NewToolTip".as_ptr(),
        ITEM_PATH.as_ptr(),
        null(),
        G_DBUS_SIGNAL_FLAGS_NONE,
        Some(updated),
        (&first.watcher.tooltip_updates as *const Cell<usize>)
            .cast_mut()
            .cast(),
        None,
    );
    requests.send(Request::Tooltip).unwrap();
    ack.recv_timeout(Duration::from_secs(8)).unwrap();
    first.wait(|| first.watcher.tooltip_updates.get() == 1);
    g_dbus_connection_signal_unsubscribe(first.bus, tooltip_subscription);
    let updated_tooltip = first.property(ITEM_PATH, ITEM, c"ToolTip");
    assert_eq!(
        CStr::from_ptr(g_variant_get_string(
            Variant::child(updated_tooltip.0, 2).0,
            null_mut()
        )),
        UPDATED_TOOLTIP
    );
    assert_eq!(
        CStr::from_ptr(g_variant_get_string(
            first.property(ITEM_PATH, ITEM, c"Title").0,
            null_mut()
        )),
        c"Tray fixture"
    );
    assert_ne!(
        g_variant_equal(
            pixmaps.0.cast(),
            first.property(ITEM_PATH, ITEM, c"IconPixmap").0.cast(),
        ),
        0
    );
    assert_eq!(first.layout().0, version);
    let checkbox = child(&root, 0);
    let disabled = child(&root, 1);
    let submenu = child(&root, 2);
    let command = child(&submenu, 0);
    let separator = child(&root, 3);
    assert_eq!(
        CStr::from_ptr(g_variant_get_string(
            check_property(&command, c"label").0,
            null_mut()
        )),
        c"Command__Name"
    );
    assert_eq!(
        g_variant_get_boolean(check_property(&disabled, c"enabled").0),
        0
    );
    assert_eq!(check_property(&checkbox, c"toggle-state").integer(), 1);
    assert_eq!(
        CStr::from_ptr(g_variant_get_string(
            check_property(&separator, c"type").0,
            null_mut()
        )),
        c"separator"
    );
    let id = |item: &Variant| Variant::child(item.0, 0).integer();
    for rejected in [id(&disabled), id(&submenu), id(&separator)] {
        first.click(rejected);
    }
    assert_eq!(
        times(SP_MENU, "1") + times(SP_MENU, "2") + times(SP_MENU, "4"),
        0
    );
    first.click(id(&command));
    first.wait(|| times(SP_MENU, "3") == 1);
    first.click(id(&checkbox));
    first.wait(|| times(SP_MENU, "0") == 1);
    let subscription = g_dbus_connection_signal_subscribe(
        first.bus,
        first.destination().as_ptr(),
        dbus_menu::INTERFACE.as_ptr(),
        c"LayoutUpdated".as_ptr(),
        dbus_menu::PATH.as_ptr(),
        null(),
        G_DBUS_SIGNAL_FLAGS_NONE,
        Some(updated),
        (&first.watcher.updates as *const Cell<usize>)
            .cast_mut()
            .cast(),
        None,
    );
    requests.send(Request::Replace).unwrap();
    ack.recv_timeout(Duration::from_secs(8)).unwrap();
    first.wait(|| first.watcher.updates.get() == 1);
    let (replacement, updated) = first.layout();
    let current_checkbox = child(&updated, 0);
    assert!(replacement > version);
    assert_ne!(id(&checkbox), id(&current_checkbox));
    assert_eq!(
        check_property(&current_checkbox, c"toggle-state").integer(),
        0
    );
    first.click(id(&checkbox));
    assert_eq!(times(SP_MENU, "0"), 1);
    first.click(id(&current_checkbox));
    first.wait(|| times(SP_MENU, "0") == 2);
    let activation = first.call(
        &first.destination(),
        ITEM_PATH,
        ITEM,
        c"Activate",
        tuple(&[g_variant_new_int32(10), g_variant_new_int32(20)]),
    );
    assert!(!activation.0.is_null());
    first.wait(|| times(SP_TRAY_ACTIVATED, "unknown") == 1);
    let context = first.call(
        &first.destination(),
        ITEM_PATH,
        ITEM,
        c"ContextMenu",
        tuple(&[g_variant_new_int32(10), g_variant_new_int32(20)]),
    );
    assert!(!context.0.is_null());
    assert_eq!(times(SP_TRAY_ACTIVATED, "unknown"), 1);
    requests.send(Request::DisableActivation).unwrap();
    ack.recv_timeout(Duration::from_secs(8)).unwrap();
    assert_eq!(
        g_variant_get_boolean(first.property(ITEM_PATH, ITEM, c"ItemIsMenu").0),
        1
    );
    let activation = first.call(
        &first.destination(),
        ITEM_PATH,
        ITEM,
        c"Activate",
        tuple(&[g_variant_new_int32(10), g_variant_new_int32(20)]),
    );
    assert!(!activation.0.is_null());
    assert_eq!(times(SP_TRAY_ACTIVATED, "unknown"), 1);

    first.set_host(false);
    first.wait(|| times(SP_TRAY_LOST, "") == 1);
    first.click(id(&current_checkbox));
    assert_eq!(times(SP_MENU, "0"), 2);
    first.set_host(true);
    first.wait(|| times(SP_TRAY_READY, "") == 2);
    first.name(false);
    first.wait(|| times(SP_TRAY_LOST, "") == 2);
    g_dbus_connection_signal_unsubscribe(first.bus, subscription);
    drop(first);

    let second = Host::open();
    second.watcher.host.set(true);
    second.name(true);
    second.wait(|| second.watcher.registrations.get() == 1);
    requests.send(Request::AssertPendingWithHost).unwrap();
    second.wait_ack(&ack);
    assert_eq!(times(SP_TRAY_READY, ""), 2);

    // The persistent watcher advertises a host even when the panel connection is absent.
    let panel = Host::open();
    *panel.watcher.item_owner.borrow_mut() = Some(second.destination());
    panel.property(ITEM_PATH, ITEM, c"Title");
    requests.send(Request::AssertPendingWithHost).unwrap();
    second.wait_ack(&ack);
    assert_eq!(panel.layout().0, replacement);
    panel.wait(|| times(SP_TRAY_READY, "") == 3);
    drop(panel);
    second.wait(|| times(SP_TRAY_LOST, "") == 3);
    requests.send(Request::AssertPendingWithHost).unwrap();
    second.wait_ack(&ack);
    assert!(second.watcher.host.get());
    assert_eq!(second.watcher.registrations.get(), 1);
    requests.send(Request::Quit).unwrap();
    ack.recv_timeout(Duration::from_secs(8)).unwrap();
    let removed = second.call(
        &second.destination(),
        dbus_menu::PATH,
        dbus_menu::INTERFACE,
        c"GetLayout",
        tuple(&[
            g_variant_new_int32(0),
            g_variant_new_int32(-1),
            array(c"s", &[]),
        ]),
    );
    assert!(removed.0.is_null());
    println!("PASS: Wayland tray retries registration, validates menu actions, and tracks live panel readers independently of the watcher");
}

#[test]
#[ignore = "requires isolated Wayland and a disposable D-Bus session"]
fn wayland_status_notifier_tracks_hosts_and_dispatches_current_menu() {
    assert_eq!(
        std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
        Ok("1")
    );
    unsafe {
        assert_eq!(sp_chromium_mode(), 1); // No WebKit process is needed to exercise the tray.
        assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
        assert_ne!(
            g_type_check_instance_is_a(
                gdk_display_get_default().cast(),
                gdk_wayland_display_get_type()
            ),
            0
        );
        APP_ICON = gdk_pixbuf_new(GDK_COLORSPACE_RGB, 1, 8, 1, 1);
        gdk_pixbuf_fill(APP_ICON, 0x123456ff);
        assert_eq!(sp_tray_activation(1), 1);
        let install =
            |tooltip: &CStr, menu: &CStr| sp_tray(tooltip.as_ptr(), c"".as_ptr(), menu.as_ptr());
        assert_eq!(install(c"Tray fixture", c"0\t12\t0\t\tSync\n0\t16\t0\t\tDisabled\n0\t2\t0\t\tGroup\n1\t0\t0\t\tCommand_Name\n0\t1\t0\t\t-"), SP_TRAY_PENDING);
        let (send, receive) = mpsc::channel();
        let (ack, completed) = mpsc::channel();
        let host = std::thread::spawn(move || fixture(send, completed));
        let deadline = Instant::now() + Duration::from_secs(25);
        while !host.is_finished() {
            while g_main_context_iteration(null_mut(), 0) != 0 {}
            if let Ok(request) = receive.try_recv() {
                match request {
                    Request::Tooltip => assert_eq!(sp_tray_tooltip(UPDATED_TOOLTIP.as_ptr()), 1),
                    Request::Replace => {
                        assert_eq!(
                            install(UPDATED_TOOLTIP, c"0\t4\t0\t\tSync\n0\t0\t0\t\tQuit"),
                            SP_TRAY_ACTIVE
                        )
                    }
                    Request::DisableActivation => assert_eq!(sp_tray_activation(0), 1),
                    Request::AssertPendingWithHost => {
                        let deadline = Instant::now() + Duration::from_secs(4);
                        loop {
                            while g_main_context_iteration(null_mut(), 0) != 0 {}
                            let known_host = TRAY.with_borrow(|tray| {
                                tray.as_ref()
                                    .and_then(|tray| tray.registration.as_ref())
                                    .is_some_and(|connection| {
                                        if connection.registered && connection.host {
                                            assert!(
                                                !connection.ready(),
                                                "watcher alone must not make the tray available"
                                            );
                                            return true;
                                        }
                                        false
                                    })
                            });
                            if known_host {
                                break;
                            }
                            assert!(Instant::now() < deadline, "host status not received");
                            std::thread::sleep(Duration::from_millis(5));
                        }
                    }
                    Request::Quit => {
                        sp_quit();
                        while g_main_context_iteration(null_mut(), 0) != 0 {}
                    }
                }
                ack.send(()).unwrap();
            }
            assert!(Instant::now() < deadline, "tray fixture did not finish");
            std::thread::sleep(Duration::from_millis(5));
        }
        host.join().unwrap();
    }
}
