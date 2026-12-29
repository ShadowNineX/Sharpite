//! Wayland tray integration with the desktop's StatusNotifierItem host.
use super::*;
use std::cell::{Cell, RefCell};
use std::collections::HashSet;
use std::ffi::{CStr, CString};
use std::ptr::null;

#[path = "dbus_menu.rs"]
mod dbus_menu;
use dbus_menu::{array, tuple, Menu, Variant};

#[cfg(test)]
#[path = "status_notifier_fixture.rs"]
mod fixture;

const ITEM: &CStr = c"org.kde.StatusNotifierItem";
const ITEM_PATH: &CStr = c"/StatusNotifierItem";
const WATCHER: &CStr = c"org.kde.StatusNotifierWatcher";
const WATCHER_PATH: &CStr = c"/StatusNotifierWatcher";
const PROPERTIES: &CStr = c"org.freedesktop.DBus.Properties";
const TIMEOUT_MS: i32 = 2000;
const MAX_REGISTER_ATTEMPTS: u8 = 5;
const ICON_SIZE: i32 = 64;

const XML: &CStr = c"<node><interface name='org.kde.StatusNotifierItem'>
    <property name='Category' type='s' access='read'/>
    <property name='Id' type='s' access='read'/>
    <property name='Title' type='s' access='read'/>
    <property name='Status' type='s' access='read'/>
    <property name='WindowId' type='i' access='read'/>
    <property name='IconThemePath' type='s' access='read'/>
    <property name='IconName' type='s' access='read'/>
    <property name='IconPixmap' type='a(iiay)' access='read'/>
    <property name='OverlayIconName' type='s' access='read'/>
    <property name='OverlayIconPixmap' type='a(iiay)' access='read'/>
    <property name='AttentionIconName' type='s' access='read'/>
    <property name='AttentionIconPixmap' type='a(iiay)' access='read'/>
    <property name='AttentionMovieName' type='s' access='read'/>
    <property name='ToolTip' type='(sa(iiay)ss)' access='read'/>
    <property name='ItemIsMenu' type='b' access='read'/>
    <property name='Menu' type='o' access='read'/>
    <method name='Activate'><arg type='i'/><arg type='i'/></method>
    <method name='ContextMenu'><arg type='i'/><arg type='i'/></method>
    <method name='SecondaryActivate'><arg type='i'/><arg type='i'/></method>
    <method name='Scroll'><arg type='i'/><arg type='s'/></method>
    <signal name='NewIcon'/><signal name='NewToolTip'/><signal name='NewTitle'/>
</interface></node>";

thread_local! {
    static TRAY: RefCell<Option<Tray>> = const { RefCell::new(None) };
    static NEXT_EPOCH: Cell<usize> = const { Cell::new(0) };
}

#[derive(PartialEq, Eq)]
struct Icon {
    width: i32,
    height: i32,
    argb: Vec<u8>,
}

impl Icon {
    unsafe fn read(path: &CStr, fallback: *mut GdkPixbuf) -> Option<Option<Self>> {
        let pixbuf = if path.to_bytes().is_empty() {
            if fallback.is_null() {
                return Some(None);
            }
            let width = gdk_pixbuf_get_width(fallback);
            let height = gdk_pixbuf_get_height(fallback);
            let largest = width.max(height);
            if largest > ICON_SIZE {
                gdk_pixbuf_scale_simple(
                    fallback,
                    ((i64::from(width) * i64::from(ICON_SIZE)) / i64::from(largest)).max(1) as i32,
                    ((i64::from(height) * i64::from(ICON_SIZE)) / i64::from(largest)).max(1) as i32,
                    GDK_INTERP_BILINEAR,
                )
            } else {
                g_object_ref(fallback.cast()).cast()
            }
        } else {
            gdk_pixbuf_new_from_file_at_scale(path.as_ptr(), ICON_SIZE, ICON_SIZE, 1, null_mut())
        };
        if pixbuf.is_null() {
            return None;
        }
        let result = Self::from_pixbuf(pixbuf);
        g_object_unref(pixbuf.cast());
        result.map(Some)
    }

    unsafe fn from_pixbuf(pixbuf: *mut GdkPixbuf) -> Option<Self> {
        let width = gdk_pixbuf_get_width(pixbuf);
        let height = gdk_pixbuf_get_height(pixbuf);
        let channels = gdk_pixbuf_get_n_channels(pixbuf);
        let stride = gdk_pixbuf_get_rowstride(pixbuf);
        let pixels = gdk_pixbuf_read_pixels(pixbuf);
        if !(1..=ICON_SIZE).contains(&width)
            || !(1..=ICON_SIZE).contains(&height)
            || !matches!(channels, 3 | 4)
            || stride < width * channels
            || pixels.is_null()
        {
            return None;
        }
        let mut argb = Vec::with_capacity((width * height * 4) as usize);
        for y in 0..height {
            let row = pixels.add(y as usize * stride as usize);
            for x in 0..width {
                let pixel = row.add((x * channels) as usize);
                let alpha = if channels == 4 { *pixel.add(3) } else { 255 };
                argb.extend_from_slice(&[alpha, *pixel, *pixel.add(1), *pixel.add(2)]);
            }
        }
        Some(Self {
            width,
            height,
            argb,
        })
    }

    unsafe fn pixmaps(icon: Option<&Self>) -> *mut GVariant {
        match icon {
            None => array(c"(iiay)", &[]),
            Some(icon) => {
                let bytes = g_variant_new_fixed_array(
                    g_variant_type_checked_(c"y".as_ptr()),
                    icon.argb.as_ptr().cast(),
                    icon.argb.len() as gsize,
                    1,
                );
                array(
                    c"(iiay)",
                    &[tuple(&[
                        g_variant_new_int32(icon.width),
                        g_variant_new_int32(icon.height),
                        bytes,
                    ])],
                )
            }
        }
    }
}

struct Tray {
    watch: u32,
    registration: Option<Registration>,
    title: CString,
    tooltip: CString,
    icon: Option<Icon>,
    menu: Menu,
    activation: bool,
}

struct Registration {
    bus: *mut GDBusConnection,
    owner: CString,
    epoch: usize,
    item: u32,
    menu: u32,
    signals: u32,
    consumer_watch: u32,
    consumers: HashSet<CString>,
    consumer_ready: bool,
    consumer_ready_idle: u32,
    cancellable: *mut GCancellable,
    retry: u32,
    attempts: u8,
    registering: bool,
    registered: bool,
    host: bool,
    host_query: usize,
}

impl Registration {
    fn ready(&self) -> bool {
        self.registered && self.host && self.consumer_ready
    }

    unsafe fn call(
        &self,
        interface: &CStr,
        method: &CStr,
        args: *mut GVariant,
        callback: GAsyncReadyCallback,
        data: gpointer,
    ) {
        g_dbus_connection_call(
            self.bus,
            self.owner.as_ptr(),
            WATCHER_PATH.as_ptr(),
            interface.as_ptr(),
            method.as_ptr(),
            args,
            null(),
            G_DBUS_CALL_FLAGS_NO_AUTO_START,
            TIMEOUT_MS,
            self.cancellable,
            callback,
            data,
        );
    }

    unsafe fn register(&mut self) {
        self.registering = true;
        self.attempts += 1;
        self.call(
            WATCHER,
            c"RegisterStatusNotifierItem",
            tuple(&[g_variant_new_string(ITEM_PATH.as_ptr())]),
            Some(registered),
            self.epoch as gpointer,
        );
    }

    unsafe fn query_host(&mut self) {
        self.host_query = self.host_query.wrapping_add(1);
        let request = Box::new(HostQuery {
            epoch: self.epoch,
            sequence: self.host_query,
        });
        self.call(
            PROPERTIES,
            c"Get",
            tuple(&[
                g_variant_new_string(WATCHER.as_ptr()),
                g_variant_new_string(c"IsStatusNotifierHostRegistered".as_ptr()),
            ]),
            Some(host_queried),
            Box::into_raw(request).cast(),
        );
    }
}

impl Drop for Registration {
    fn drop(&mut self) {
        unsafe {
            g_cancellable_cancel(self.cancellable);
            if self.retry != 0 {
                g_source_remove(self.retry);
            }
            if self.signals != 0 {
                g_dbus_connection_signal_unsubscribe(self.bus, self.signals);
            }
            if self.consumer_watch != 0 {
                g_dbus_connection_signal_unsubscribe(self.bus, self.consumer_watch);
            }
            if self.consumer_ready_idle != 0 {
                g_source_remove(self.consumer_ready_idle);
            }
            if self.menu != 0 {
                g_dbus_connection_unregister_object(self.bus, self.menu);
            }
            if self.item != 0 {
                g_dbus_connection_unregister_object(self.bus, self.item);
            }
            g_object_unref(self.cancellable.cast());
            g_object_unref(self.bus.cast());
        }
    }
}

unsafe fn emit_signal(
    bus: *mut GDBusConnection,
    path: &CStr,
    interface: &CStr,
    name: &CStr,
    value: *mut GVariant,
) {
    g_dbus_connection_emit_signal(
        bus,
        null(),
        path.as_ptr(),
        interface.as_ptr(),
        name.as_ptr(),
        value,
        null_mut(),
    );
}

unsafe fn notify_ready(change: Option<(bool, bool)>) {
    if let Some((before, after)) = change {
        if before != after && QUITTING == 0 {
            let kind = if after { SP_TRAY_READY } else { SP_TRAY_LOST };
            emit(0, kind, c"".as_ptr(), c"".as_ptr());
        }
    }
}

unsafe extern "C" fn retry_registration(data: gpointer) -> gboolean {
    with_registration(data as usize, |connection| {
        connection.retry = 0;
        connection.register();
    });
    0
}

fn with_registration<T>(epoch: usize, action: impl FnOnce(&mut Registration) -> T) -> Option<T> {
    TRAY.with_borrow_mut(|state| {
        let connection = state.as_mut()?.registration.as_mut()?;
        (connection.epoch == epoch).then(|| action(connection))
    })
}

unsafe extern "C" fn registered(bus: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let response = Variant(g_dbus_connection_call_finish(
        bus.cast(),
        result,
        null_mut(),
    ));
    notify_ready(with_registration(data as usize, |connection| {
        let before = connection.ready();
        connection.registering = false;
        connection.registered = !response.0.is_null()
            && g_variant_is_of_type(response.0, g_variant_type_checked_(c"()".as_ptr())) != 0;
        if connection.registered {
            connection.query_host();
        } else if connection.attempts < MAX_REGISTER_ATTEMPTS {
            let delay = 250 << (connection.attempts - 1);
            connection.retry = g_timeout_add(delay, Some(retry_registration), data);
        }
        (before, connection.ready())
    }));
}

struct HostQuery {
    epoch: usize,
    sequence: usize,
}

unsafe extern "C" fn host_queried(bus: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let request = Box::from_raw(data.cast::<HostQuery>());
    let response = Variant(g_dbus_connection_call_finish(
        bus.cast(),
        result,
        null_mut(),
    ));
    let host = !response.0.is_null()
        && g_variant_is_of_type(response.0, g_variant_type_checked_(c"(v)".as_ptr())) != 0
        && {
            let property = Variant::child(response.0, 0);
            let value = Variant(g_variant_get_variant(property.0));
            g_variant_is_of_type(value.0, g_variant_type_checked_(c"b".as_ptr())) != 0
                && g_variant_get_boolean(value.0) != 0
        };
    notify_ready(with_registration(request.epoch, |connection| {
        let before = connection.ready();
        if connection.host_query == request.sequence {
            connection.host = host;
        }
        (before, connection.ready())
    }));
}

unsafe extern "C" fn watcher_signal(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    name: *const c_char,
    _: *mut GVariant,
    data: gpointer,
) {
    let name = CStr::from_ptr(name);
    if matches!(
        name.to_bytes(),
        b"StatusNotifierHostRegistered" | b"StatusNotifierHostUnregistered"
    ) {
        with_registration(data as usize, |connection| {
            if name == c"StatusNotifierHostRegistered"
                && !connection.registered
                && !connection.registering
                && connection.retry == 0
            {
                connection.attempts = 0;
                connection.register();
            }
            connection.query_host();
        });
    }
}

unsafe fn remember_consumer(epoch: usize, sender: *const c_char) {
    if sender.is_null() || g_dbus_is_unique_name(sender) == 0 {
        return;
    }
    with_registration(epoch, |connection| {
        if g_strcmp0(sender, g_dbus_connection_get_unique_name(connection.bus)) != 0 {
            let sender = CStr::from_ptr(sender);
            if !connection.consumers.contains(sender) {
                connection.consumers.insert(sender.to_owned());
            }
            if !connection.consumer_ready && connection.consumer_ready_idle == 0 {
                // Method and signal delivery use the same main context. Drain queued
                // name losses before publishing availability for a new reader.
                connection.consumer_ready_idle =
                    g_idle_add(Some(confirm_consumer), epoch as gpointer);
            }
        }
    });
}

unsafe extern "C" fn confirm_consumer(data: gpointer) -> gboolean {
    notify_ready(with_registration(data as usize, |connection| {
        let before = connection.ready();
        connection.consumer_ready_idle = 0;
        connection.consumer_ready = !connection.consumers.is_empty();
        (before, connection.ready())
    }));
    0
}

unsafe extern "C" fn consumer_name_changed(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    args: *mut GVariant,
    data: gpointer,
) {
    let name = Variant::child(args, 0);
    let name = g_variant_get_string(name.0, null_mut());
    if g_dbus_is_unique_name(name) == 0 {
        return;
    }
    let new_owner = Variant::child(args, 2);
    if *g_variant_get_string(new_owner.0, null_mut()) != 0 {
        return;
    }
    notify_ready(with_registration(data as usize, |connection| {
        let before = connection.ready();
        connection.consumers.remove(CStr::from_ptr(name));
        if connection.consumers.is_empty() {
            connection.consumer_ready = false;
        }
        (before, connection.ready())
    }));
}

unsafe fn export(
    bus: *mut GDBusConnection,
    xml: &CStr,
    interface: &CStr,
    path: &CStr,
    vtable: *const GDBusInterfaceVTable,
    epoch: usize,
) -> u32 {
    let info = g_dbus_node_info_new_for_xml(xml.as_ptr(), null_mut());
    if info.is_null() {
        return 0;
    }
    let interface = g_dbus_node_info_lookup_interface(info, interface.as_ptr());
    let id = g_dbus_connection_register_object(
        bus,
        path.as_ptr(),
        interface,
        vtable,
        epoch as gpointer,
        None,
        null_mut(),
    );
    g_dbus_node_info_unref(info);
    id
}

unsafe extern "C" fn appeared(
    bus: *mut GDBusConnection,
    _: *const c_char,
    owner: *const c_char,
    _: gpointer,
) {
    if QUITTING != 0 {
        return;
    }
    TRAY.with_borrow_mut(|state| {
        let Some(tray) = state.as_mut() else { return };
        let epoch = NEXT_EPOCH.with(|next| {
            let value = next.get().wrapping_add(1);
            next.set(value);
            value
        });
        let mut connection = Registration {
            bus: g_object_ref(bus.cast()).cast(),
            owner: CStr::from_ptr(owner).to_owned(),
            epoch,
            cancellable: g_cancellable_new(),
            item: 0,
            menu: 0,
            signals: 0,
            consumer_watch: 0,
            consumers: HashSet::new(),
            consumer_ready: false,
            consumer_ready_idle: 0,
            retry: 0,
            attempts: 0,
            registering: false,
            registered: false,
            host: false,
            host_query: 0,
        };
        // A persistent watcher can report a host after the panel has exited.
        // Observe consumer disconnects before offering the item to the watcher.
        connection.consumer_watch = g_dbus_connection_signal_subscribe(
            bus,
            c"org.freedesktop.DBus".as_ptr(),
            c"org.freedesktop.DBus".as_ptr(),
            c"NameOwnerChanged".as_ptr(),
            c"/org/freedesktop/DBus".as_ptr(),
            null(),
            G_DBUS_SIGNAL_FLAGS_NONE,
            Some(consumer_name_changed),
            epoch as gpointer,
            None,
        );
        connection.item = export(bus, XML, ITEM, ITEM_PATH, &raw const ITEM_VTABLE, epoch);
        if connection.item == 0 {
            return;
        }
        connection.menu = export(
            bus,
            dbus_menu::XML,
            dbus_menu::INTERFACE,
            dbus_menu::PATH,
            &raw const MENU_VTABLE,
            epoch,
        );
        if connection.menu == 0 {
            return;
        }
        connection.signals = g_dbus_connection_signal_subscribe(
            bus,
            owner,
            WATCHER.as_ptr(),
            null(),
            WATCHER_PATH.as_ptr(),
            null(),
            G_DBUS_SIGNAL_FLAGS_NONE,
            Some(watcher_signal),
            epoch as gpointer,
            None,
        );
        connection.register();
        tray.registration = Some(connection);
    });
}

unsafe extern "C" fn vanished(_: *mut GDBusConnection, _: *const c_char, _: gpointer) {
    let previous =
        TRAY.with_borrow_mut(|state| state.as_mut().and_then(|tray| tray.registration.take()));
    if let Some(connection) = previous {
        let was_ready = connection.ready();
        drop(connection);
        notify_ready(Some((was_ready, false)));
    }
}

unsafe extern "C" fn item_property(
    _: *mut GDBusConnection,
    sender: *const c_char,
    _: *const c_char,
    _: *const c_char,
    name: *const c_char,
    _: *mut *mut GError,
    data: gpointer,
) -> *mut GVariant {
    let name = CStr::from_ptr(name).to_bytes();
    let result = TRAY.with_borrow(|state| {
        let Some(tray) = state.as_ref().filter(|tray| {
            tray.registration
                .as_ref()
                .is_some_and(|connection| connection.epoch == data as usize)
        }) else {
            return null_mut();
        };
        let icon = tray.icon.as_ref();
        let icon_name = if icon.is_some() {
            c""
        } else {
            c"applications-system"
        };
        match name {
            b"Category" => g_variant_new_string(c"ApplicationStatus".as_ptr()),
            b"Id" => {
                let name = g_get_prgname();
                g_variant_new_string(
                    if name.is_null() || g_utf8_validate(name, -1, null_mut()) == 0 {
                        c"sharpite".as_ptr()
                    } else {
                        name
                    },
                )
            }
            b"Title" => g_variant_new_string(tray.title.as_ptr()),
            b"Status" => g_variant_new_string(c"Active".as_ptr()),
            b"WindowId" => g_variant_new_int32(0),
            b"IconThemePath" => g_variant_new_string(c"".as_ptr()),
            b"IconName" => g_variant_new_string(icon_name.as_ptr()),
            b"IconPixmap" => Icon::pixmaps(icon),
            b"OverlayIconName" | b"AttentionIconName" | b"AttentionMovieName" => {
                g_variant_new_string(c"".as_ptr())
            }
            b"OverlayIconPixmap" | b"AttentionIconPixmap" => Icon::pixmaps(None),
            b"ToolTip" => tuple(&[
                g_variant_new_string(icon_name.as_ptr()),
                Icon::pixmaps(icon),
                g_variant_new_string(tray.tooltip.as_ptr()),
                g_variant_new_string(c"".as_ptr()),
            ]),
            b"ItemIsMenu" => g_variant_new_boolean((!tray.activation) as i32),
            b"Menu" => g_variant_new_object_path(dbus_menu::PATH.as_ptr()),
            _ => null_mut(),
        }
    });
    if !result.is_null() && matches!(name, b"IconName" | b"IconPixmap") {
        remember_consumer(data as usize, sender);
    }
    result
}

unsafe extern "C" fn item_call(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    method: *const c_char,
    _: *mut GVariant,
    reply: *mut GDBusMethodInvocation,
    data: gpointer,
) {
    let activated = QUITTING == 0
        && CStr::from_ptr(method) == c"Activate"
        && TRAY.with_borrow(|state| {
            state.as_ref().is_some_and(|tray| {
                tray.activation
                    && tray.registration.as_ref().is_some_and(|connection| {
                        connection.epoch == data as usize && connection.ready()
                    })
            })
        });
    g_dbus_method_invocation_return_value(reply, null_mut());
    if activated {
        emit(0, SP_TRAY_ACTIVATED, c"unknown".as_ptr(), c"".as_ptr());
    }
}

unsafe extern "C" fn menu_property(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    name: *const c_char,
    _: *mut *mut GError,
    _: gpointer,
) -> *mut GVariant {
    Menu::property(CStr::from_ptr(name))
}

unsafe extern "C" fn menu_call(
    _: *mut GDBusConnection,
    sender: *const c_char,
    _: *const c_char,
    _: *const c_char,
    method: *const c_char,
    args: *mut GVariant,
    reply: *mut GDBusMethodInvocation,
    data: gpointer,
) {
    let method = CStr::from_ptr(method);
    let result = TRAY.with_borrow(|state| {
        let tray = state.as_ref()?;
        let connection = tray.registration.as_ref()?;
        if connection.epoch != data as usize {
            return None;
        }
        let (response, indices) = tray.menu.call(method, args)?;
        Some((
            response,
            tray.menu.revision,
            if connection.ready() {
                indices
            } else {
                Vec::new()
            },
        ))
    });
    let Some((response, revision, indices)) = result else {
        g_dbus_method_invocation_return_dbus_error(
            reply,
            c"com.canonical.dbusmenu.Error.InvalidMenuItem".as_ptr(),
            c"Invalid or outdated tray menu request.".as_ptr(),
        );
        return;
    };
    if method == c"GetLayout" {
        remember_consumer(data as usize, sender);
    }
    g_dbus_method_invocation_return_value(reply, response);
    for index in indices {
        if QUITTING != 0
            || !TRAY.with_borrow(|state| {
                state.as_ref().is_some_and(|tray| {
                    tray.menu.revision == revision
                        && tray.registration.as_ref().is_some_and(|connection| {
                            connection.epoch == data as usize && connection.ready()
                        })
                })
            })
        {
            break;
        }
        let value = CString::new(index.to_string()).unwrap();
        emit(0, SP_MENU, value.as_ptr(), c"".as_ptr());
    }
}

static mut ITEM_VTABLE: GDBusInterfaceVTable = GDBusInterfaceVTable {
    method_call: Some(item_call),
    get_property: Some(item_property),
    set_property: None,
    padding: [null_mut(); 8],
};
static mut MENU_VTABLE: GDBusInterfaceVTable = GDBusInterfaceVTable {
    method_call: Some(menu_call),
    get_property: Some(menu_property),
    set_property: None,
    padding: [null_mut(); 8],
};

pub(super) unsafe fn set_activation(enabled: bool) {
    TRAY.with_borrow_mut(|state| {
        let Some(tray) = state.as_mut() else { return };
        if tray.activation == enabled {
            return;
        }
        tray.activation = enabled;
        if let Some(connection) = &tray.registration {
            let mode = g_variant_new_dict_entry(
                g_variant_new_string(c"ItemIsMenu".as_ptr()),
                g_variant_new_variant(g_variant_new_boolean((!enabled) as i32)),
            );
            emit_signal(
                connection.bus,
                ITEM_PATH,
                PROPERTIES,
                c"PropertiesChanged",
                tuple(&[
                    g_variant_new_string(ITEM.as_ptr()),
                    array(c"{sv}", &[mode]),
                    array(c"s", &[]),
                ]),
            );
        }
    });
}

pub(super) unsafe fn set_tooltip(tooltip: &CStr) -> bool {
    TRAY.with_borrow_mut(|state| {
        let Some(tray) = state.as_mut() else {
            return false;
        };
        if tray.tooltip.as_c_str() != tooltip {
            tray.tooltip = tooltip.to_owned();
            if let Some(connection) = &tray.registration {
                emit_signal(connection.bus, ITEM_PATH, ITEM, c"NewToolTip", null_mut());
            }
        }
        true
    })
}

pub(super) unsafe fn update(
    tooltip: &CStr,
    icon: &CStr,
    fallback: *mut GdkPixbuf,
    menu: &CStr,
    activation: bool,
) -> i32 {
    if tooltip.to_str().is_err() {
        return SP_TRAY_UNAVAILABLE;
    }
    let Some(icon) = Icon::read(icon, fallback) else {
        return SP_TRAY_UNAVAILABLE;
    };
    TRAY.with_borrow_mut(|state| {
        let Some(menu) = Menu::parse(menu, state.as_ref().map(|tray| &tray.menu)) else {
            return SP_TRAY_UNAVAILABLE;
        };
        if let Some(tray) = state.as_mut() {
            let tooltip_changed = tray.tooltip.as_c_str() != tooltip;
            let icon_changed = tray.icon != icon;
            // Full installation still accepts a new display title. A menu-only
            // update carries the current tooltip and preserves the title.
            if tooltip_changed {
                tray.title = tooltip.to_owned();
            }
            tray.tooltip = tooltip.to_owned();
            tray.icon = icon;
            tray.menu = menu;
            let Some(connection) = &tray.registration else {
                return SP_TRAY_PENDING;
            };
            if tooltip_changed {
                emit_signal(connection.bus, ITEM_PATH, ITEM, c"NewTitle", null_mut());
            }
            if icon_changed {
                emit_signal(connection.bus, ITEM_PATH, ITEM, c"NewIcon", null_mut());
            }
            if tooltip_changed || icon_changed {
                emit_signal(connection.bus, ITEM_PATH, ITEM, c"NewToolTip", null_mut());
            }
            emit_signal(
                connection.bus,
                dbus_menu::PATH,
                dbus_menu::INTERFACE,
                c"LayoutUpdated",
                tuple(&[
                    g_variant_new_uint32(tray.menu.revision),
                    g_variant_new_int32(0),
                ]),
            );
            return if connection.ready() {
                SP_TRAY_ACTIVE
            } else {
                SP_TRAY_PENDING
            };
        }
        let watch = g_bus_watch_name(
            G_BUS_TYPE_SESSION,
            WATCHER.as_ptr(),
            G_BUS_NAME_WATCHER_FLAGS_NONE,
            Some(appeared),
            Some(vanished),
            null_mut(),
            None,
        );
        if watch == 0 {
            return SP_TRAY_UNAVAILABLE;
        }
        *state = Some(Tray {
            watch,
            registration: None,
            title: tooltip.to_owned(),
            tooltip: tooltip.to_owned(),
            icon,
            menu,
            activation,
        });
        SP_TRAY_PENDING
    })
}

pub(super) unsafe fn shutdown() {
    if let Some(tray) = TRAY.with_borrow_mut(Option::take) {
        g_bus_unwatch_name(tray.watch);
    }
}
