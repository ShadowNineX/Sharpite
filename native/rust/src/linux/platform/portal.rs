//! A dedicated D-Bus client owns the portal sessions. All registration state is
//! confined to GTK's main context. GLib holds a strong reference for each
//! callback, so removing a key while a request is in flight is safe.
use super::*;
use std::cell::{Cell, RefCell};
use std::collections::HashMap;
use std::rc::Rc;

const NAME: &CStr = c"org.freedesktop.portal.Desktop";
const PATH: &CStr = c"/org/freedesktop/portal/desktop";
const SHORTCUTS: &CStr = c"org.freedesktop.portal.GlobalShortcuts";
const REGISTRY: &CStr = c"org.freedesktop.host.portal.Registry";
const REQUEST: &CStr = c"org.freedesktop.portal.Request";
const SESSION: &CStr = c"org.freedesktop.portal.Session";
const UNAVAILABLE: Option<&CStr> = Some(c"unavailable");

#[derive(Default)]
struct Portal {
    app: Option<CString>,
    owner: Option<CString>,
    bus: *mut GDBusConnection,
    connecting: *mut GCancellable,
    watch: u32,
    disconnect: gulong,
    ready: bool,
    keys: HashMap<i32, Rc<Key>>,
}

thread_local! {static PORTAL:RefCell<Portal>=RefCell::new(Portal::default());}

#[derive(Clone, Copy, PartialEq, Default)]
enum Stage {
    #[default]
    Waiting,
    Creating,
    Binding,
    Bound,
    Removed,
}

#[derive(Default)]
struct Key {
    index: i32,
    id: CString,
    trigger: CString,
    description: CString,
    stage: Cell<Stage>,
    bus: Cell<*mut GDBusConnection>,
    owner: RefCell<CString>,
    session: RefCell<Option<CString>>,
    request: RefCell<Option<CString>>,
    response: Cell<*mut GVariant>,
    returned: Cell<bool>,
    pressed: Cell<bool>,
    timeout: Cell<u32>,
    response_signal: Cell<u32>,
    session_signal: Cell<u32>,
    shortcut_signal: Cell<u32>,
}

impl Drop for Key {
    fn drop(&mut self) {
        unsafe {
            if !self.bus.get().is_null() {
                g_object_unref(self.bus.get().cast())
            }
            if !self.response.get().is_null() {
                g_variant_unref(self.response.get())
            }
        }
    }
}

struct Variant(*mut GVariant);
impl Drop for Variant {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { g_variant_unref(self.0) }
        }
    }
}

unsafe fn signal_data(data: gpointer) -> Rc<Key> {
    Rc::increment_strong_count(data.cast::<Key>());
    Rc::from_raw(data.cast())
}

fn retain(key: &Rc<Key>) -> gpointer {
    Rc::into_raw(key.clone()).cast_mut().cast()
}

unsafe extern "C" fn release(data: gpointer) {
    drop(Rc::from_raw(data.cast::<Key>()))
}

fn ptr(value: Option<&CStr>) -> *const c_char {
    value.map_or(null(), CStr::as_ptr)
}

unsafe fn is_type(value: *mut GVariant, signature: &CStr) -> bool {
    !value.is_null() && g_variant_is_of_type(value, signature.as_ptr().cast()) != 0
}

unsafe fn dict(values: &[(&CStr, &CStr)]) -> *mut GVariant {
    let mut builder = GVariantBuilder::default();
    g_variant_builder_init(&mut builder, c"a{sv}".as_ptr().cast());
    for (name, value) in values {
        g_variant_builder_add(
            &mut builder,
            c"{sv}".as_ptr(),
            name.as_ptr(),
            g_variant_new_string(value.as_ptr()),
        );
    }
    g_variant_builder_end(&mut builder)
}

unsafe fn token() -> CString {
    let id = g_uuid_string_random();
    let value = CStr::from_ptr(id).to_string_lossy().replace('-', "_");
    g_free(id.cast());
    CString::new(format!("sharpite_{value}")).unwrap()
}

impl Key {
    unsafe fn path(&self, kind: &str, token: &CStr) -> CString {
        let name =
            CStr::from_ptr(g_dbus_connection_get_unique_name(self.bus.get())).to_string_lossy();
        let sender = name.trim_start_matches(':').replace('.', "_");
        CString::new(format!(
            "{}/{kind}/{sender}/{}",
            PATH.to_string_lossy(),
            token.to_string_lossy()
        ))
        .unwrap()
    }
    unsafe fn notify(&self, kind: i32, status: Option<&CStr>) {
        if QUITTING == 0 {
            let index = CString::new(self.index.to_string()).unwrap();
            emit(0, kind, index.as_ptr(), ptr(status));
        }
    }
    unsafe fn close(&self, path: Option<&CStr>, interface: &CStr) {
        let Some(path) = path else { return };
        if g_dbus_connection_is_closed(self.bus.get()) == 0 {
            g_dbus_connection_call(
                self.bus.get(),
                self.owner.borrow().as_ptr(),
                path.as_ptr(),
                interface.as_ptr(),
                c"Close".as_ptr(),
                null_mut(),
                null(),
                G_DBUS_CALL_FLAGS_NO_AUTO_START,
                -1,
                null_mut(),
                None,
                null_mut(),
            );
        }
    }
    unsafe fn unsubscribe(&self, id: &Cell<u32>) {
        let old = id.replace(0);
        if old != 0 {
            g_dbus_connection_signal_unsubscribe(self.bus.get(), old)
        }
    }
    unsafe fn stop_request(&self) {
        self.unsubscribe(&self.response_signal);
        let timer = self.timeout.replace(0);
        if timer != 0 {
            g_source_remove(timer);
        }
        drop(Variant(self.response.replace(null_mut())));
    }
    unsafe fn finish(&self, status: Option<&CStr>) {
        let previous = self.stage.replace(Stage::Removed);
        if previous == Stage::Removed {
            return;
        }
        self.stop_request();
        self.unsubscribe(&self.session_signal);
        self.unsubscribe(&self.shortcut_signal);
        self.close(self.request.borrow().as_deref(), REQUEST);
        self.close(self.session.borrow().as_deref(), SESSION);
        PORTAL.with_borrow_mut(|p| {
            if p.keys
                .get(&self.index)
                .is_some_and(|k| std::ptr::eq(k.as_ref(), self))
            {
                p.keys.remove(&self.index);
            }
        });
        if status.is_some() {
            if previous == Stage::Bound {
                self.notify(SP_HOTKEY_PORTAL_CLOSED, None)
            } else {
                self.notify(SP_HOTKEY_PORTAL_BOUND, status)
            }
        }
    }
    unsafe fn valid_sender(&self, bus: *mut GDBusConnection, sender: *const c_char) -> bool {
        QUITTING == 0
            && self.stage.get() != Stage::Removed
            && !sender.is_null()
            && self.bus.get() == bus
            && CStr::from_ptr(sender) == self.owner.borrow().as_c_str()
            && PORTAL
                .with_borrow(|p| bus == p.bus && p.owner.as_deref() == Some(CStr::from_ptr(sender)))
    }
    unsafe fn contains_shortcut(&self, items: *mut GVariant) -> bool {
        if !is_type(items, c"a(sa{sv})") || g_variant_n_children(items) != 1 {
            return false;
        }
        let row = Variant(g_variant_get_child_value(items, 0));
        let id = Variant(g_variant_get_child_value(row.0, 0));
        CStr::from_ptr(g_variant_get_string(id.0, null_mut())) == self.id.as_c_str()
    }
    unsafe fn subscribe(
        self: &Rc<Self>,
        interface: &CStr,
        member: Option<&CStr>,
        path: &CStr,
        arg: Option<&CStr>,
        callback: GDBusSignalCallback,
    ) -> u32 {
        let flags = if arg.is_some() {
            G_DBUS_SIGNAL_FLAGS_MATCH_ARG0_PATH
        } else {
            G_DBUS_SIGNAL_FLAGS_NONE
        };
        g_dbus_connection_signal_subscribe(
            self.bus.get(),
            self.owner.borrow().as_ptr(),
            interface.as_ptr(),
            ptr(member),
            path.as_ptr(),
            ptr(arg),
            flags,
            callback,
            retain(self),
            Some(release),
        )
    }
    unsafe fn request(self: &Rc<Self>, method: &CStr, token: &CStr, parameters: *mut GVariant) {
        let path = self.path("request", token);
        self.returned.set(false);
        self.response_signal.set(self.subscribe(
            REQUEST,
            Some(c"Response"),
            &path,
            None,
            Some(response),
        ));
        self.request.replace(Some(path));
        g_dbus_connection_call(
            self.bus.get(),
            self.owner.borrow().as_ptr(),
            PATH.as_ptr(),
            SHORTCUTS.as_ptr(),
            method.as_ptr(),
            parameters,
            c"(o)".as_ptr().cast(),
            G_DBUS_CALL_FLAGS_NO_AUTO_START,
            10000,
            null_mut(),
            Some(returned),
            retain(self),
        );
    }
    unsafe fn create(self: &Rc<Self>) {
        if self.stage.get() != Stage::Waiting {
            return;
        }
        PORTAL.with_borrow(|p| {
            self.bus.set(g_object_ref(p.bus.cast()).cast());
            self.owner.replace(p.owner.clone().unwrap());
        });
        self.stage.set(Stage::Creating);
        let session_token = token();
        let handle = token();
        let session = self.path("session", &session_token);
        self.session_signal.set(self.subscribe(
            SESSION,
            Some(c"Closed"),
            &session,
            None,
            Some(closed),
        ));
        self.session.replace(Some(session));
        // Creating a session is noninteractive. Binding may wait for a user.
        self.timeout.set(g_timeout_add_seconds_full(
            0,
            15,
            Some(timed_out),
            retain(self),
            Some(release),
        ));
        let options = dict(&[
            (c"handle_token", &handle),
            (c"session_handle_token", &session_token),
        ]);
        self.request(
            c"CreateSession",
            &handle,
            g_variant_new(c"(@a{sv})".as_ptr(), options),
        );
    }
    unsafe fn bind(self: &Rc<Self>) {
        self.stage.set(Stage::Binding);
        let session = self.session.borrow();
        self.shortcut_signal.set(self.subscribe(
            SHORTCUTS,
            None,
            PATH,
            session.as_deref(),
            Some(shortcut),
        ));
        let mut shortcuts = GVariantBuilder::default();
        g_variant_builder_init(&mut shortcuts, c"a(sa{sv})".as_ptr().cast());
        let properties = dict(&[
            (c"description", &self.description),
            (c"preferred_trigger", &self.trigger),
        ]);
        g_variant_builder_add(
            &mut shortcuts,
            c"(s@a{sv})".as_ptr(),
            self.id.as_ptr(),
            properties,
        );
        let handle = token();
        let options = dict(&[(c"handle_token", &handle)]);
        self.request(
            c"BindShortcuts",
            &handle,
            g_variant_new(
                c"(o@a(sa{sv})s@a{sv})".as_ptr(),
                ptr(session.as_deref()),
                g_variant_builder_end(&mut shortcuts),
                c"".as_ptr(),
                options,
            ),
        );
    }
    unsafe fn complete(self: &Rc<Self>) {
        // The Response signal can arrive before the asynchronous method reply.
        if !self.returned.get() || self.response.get().is_null() {
            return;
        }
        let response = Variant(self.response.replace(null_mut()));
        let status = Variant(g_variant_get_child_value(response.0, 0));
        let results = Variant(g_variant_get_child_value(response.0, 1));
        self.stop_request();
        self.request.take();
        match g_variant_get_uint32(status.0) {
            0 => {}
            1 => return self.finish(Some(c"cancelled")),
            _ => return self.finish(UNAVAILABLE),
        }
        if self.stage.get() == Stage::Creating {
            let session = Variant(g_variant_lookup_value(
                results.0,
                c"session_handle".as_ptr(),
                null(),
            ));
            if !(is_type(session.0, c"s") || is_type(session.0, c"o"))
                || Some(CStr::from_ptr(g_variant_get_string(session.0, null_mut())))
                    != self.session.borrow().as_deref()
            {
                return self.finish(UNAVAILABLE);
            }
            self.bind();
        } else {
            let items = Variant(g_variant_lookup_value(
                results.0,
                c"shortcuts".as_ptr(),
                c"a(sa{sv})".as_ptr().cast(),
            ));
            if !self.contains_shortcut(items.0) {
                return self.finish(UNAVAILABLE);
            }
            self.stage.set(Stage::Bound);
            self.notify(SP_HOTKEY_PORTAL_BOUND, Some(c"bound"));
        }
    }
}

unsafe extern "C" fn timed_out(data: gpointer) -> gboolean {
    let k = signal_data(data);
    k.timeout.set(0);
    k.finish(UNAVAILABLE);
    0
}

unsafe extern "C" fn returned(source: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let k = Rc::from_raw(data.cast::<Key>());
    let reply = Variant(g_dbus_connection_call_finish(
        source.cast(),
        result,
        null_mut(),
    ));
    let matched = if is_type(reply.0, c"(o)") {
        let path = Variant(g_variant_get_child_value(reply.0, 0));
        Some(CStr::from_ptr(g_variant_get_string(path.0, null_mut())))
            == k.request.borrow().as_deref()
    } else {
        false
    };
    if k.stage.get() == Stage::Removed {
        // A request can still be exported after the initial cancellation.
        if matched {
            k.close(k.request.borrow().as_deref(), REQUEST);
            k.close(k.session.borrow().as_deref(), SESSION);
        }
    } else if QUITTING != 0 || !matched {
        k.finish(UNAVAILABLE);
    } else {
        k.returned.set(true);
        k.complete();
    }
}

unsafe extern "C" fn response(
    bus: *mut GDBusConnection,
    sender: *const c_char,
    path: *const c_char,
    _: *const c_char,
    _: *const c_char,
    args: *mut GVariant,
    data: gpointer,
) {
    let k = signal_data(data);
    if !k.valid_sender(bus, sender)
        || k.request.borrow().as_deref() != Some(CStr::from_ptr(path))
        || !k.response.get().is_null()
    {
        return;
    }
    if !is_type(args, c"(ua{sv})") {
        return k.finish(UNAVAILABLE);
    }
    k.response.set(g_variant_ref(args));
    k.complete();
}

unsafe extern "C" fn closed(
    bus: *mut GDBusConnection,
    sender: *const c_char,
    path: *const c_char,
    _: *const c_char,
    _: *const c_char,
    args: *mut GVariant,
    data: gpointer,
) {
    let k = signal_data(data);
    if k.valid_sender(bus, sender)
        && k.session.borrow().as_deref() == Some(CStr::from_ptr(path))
        && is_type(args, c"(a{sv})")
    {
        k.session.take();
        k.finish(UNAVAILABLE);
    }
}

unsafe extern "C" fn shortcut(
    bus: *mut GDBusConnection,
    sender: *const c_char,
    _: *const c_char,
    _: *const c_char,
    member: *const c_char,
    args: *mut GVariant,
    data: gpointer,
) {
    let k = signal_data(data);
    if k.stage.get() != Stage::Bound || !k.valid_sender(bus, sender) {
        return;
    }
    let member = CStr::from_ptr(member);
    let changed = member == c"ShortcutsChanged";
    if !is_type(
        args,
        if changed {
            c"(oa(sa{sv}))"
        } else {
            c"(osta{sv})"
        },
    ) {
        return;
    }
    let session = Variant(g_variant_get_child_value(args, 0));
    if Some(CStr::from_ptr(g_variant_get_string(session.0, null_mut())))
        != k.session.borrow().as_deref()
    {
        return;
    }
    let value = Variant(g_variant_get_child_value(args, 1));
    if changed {
        if !k.contains_shortcut(value.0) {
            k.finish(UNAVAILABLE)
        }
        return;
    }
    let down = member == c"Activated";
    if (!down && member != c"Deactivated")
        || CStr::from_ptr(g_variant_get_string(value.0, null_mut())) != k.id.as_c_str()
        || k.pressed.replace(down) == down
    {
        return;
    }
    k.notify(if down { SP_HOTKEY } else { SP_HOTKEY_RELEASED }, None);
}

unsafe fn reset(report: bool) {
    let state = PORTAL.with_borrow_mut(|p| {
        let app = p.app.clone();
        std::mem::replace(
            p,
            Portal {
                app,
                ..Portal::default()
            },
        )
    });
    if !state.connecting.is_null() {
        g_cancellable_cancel(state.connecting);
        g_object_unref(state.connecting.cast());
    }
    if state.watch != 0 {
        g_bus_unwatch_name(state.watch)
    }
    if state.disconnect != 0 {
        g_signal_handler_disconnect(state.bus.cast(), state.disconnect)
    }
    for key in state.keys.values() {
        key.finish(if report { UNAVAILABLE } else { None })
    }
    if !state.bus.is_null() {
        if g_dbus_connection_is_closed(state.bus) == 0 {
            g_dbus_connection_close(state.bus, null_mut(), None, null_mut())
        }
        g_object_unref(state.bus.cast());
    }
}

unsafe fn ready() {
    let pending = PORTAL.with_borrow_mut(|p| {
        p.ready = true;
        p.keys.values().cloned().collect::<Vec<_>>()
    });
    for key in pending {
        key.create()
    }
}

unsafe extern "C" fn registered(source: *mut GObject, result: *mut GAsyncResult, _: gpointer) {
    let mut error = null_mut();
    let reply = Variant(g_dbus_connection_call_finish(
        source.cast(),
        result,
        &mut error,
    ));
    let supported = !reply.0.is_null()
        || (!error.is_null()
            && (*error).domain == g_dbus_error_quark()
            && ((*error).code == G_DBUS_ERROR_UNKNOWN_METHOD as i32
                || (*error).code == G_DBUS_ERROR_UNKNOWN_INTERFACE as i32));
    if !error.is_null() {
        g_error_free(error)
    }
    if QUITTING != 0 || PORTAL.with_borrow(|p| source.cast() != p.bus) {
        return;
    }
    if supported {
        ready()
    } else {
        reset(true)
    }
}

unsafe extern "C" fn appeared(
    bus: *mut GDBusConnection,
    _: *const c_char,
    owner: *const c_char,
    _: gpointer,
) {
    if QUITTING != 0 || PORTAL.with_borrow(|p| p.bus != bus) {
        return;
    }
    let app = PORTAL.with_borrow_mut(|p| {
        p.owner = Some(CStr::from_ptr(owner).to_owned());
        p.app.clone().unwrap()
    });
    // Sandboxed packages derive their identity from the container metadata.
    if std::path::Path::new("/.flatpak-info").is_file()
        || (std::env::var_os("SNAP").is_some() && std::env::var_os("SNAP_NAME").is_some())
    {
        return ready();
    }
    g_dbus_connection_call(
        bus,
        owner,
        PATH.as_ptr(),
        REGISTRY.as_ptr(),
        c"Register".as_ptr(),
        g_variant_new(c"(s@a{sv})".as_ptr(), app.as_ptr(), dict(&[])),
        c"()".as_ptr().cast(),
        G_DBUS_CALL_FLAGS_NO_AUTO_START,
        10000,
        null_mut(),
        Some(registered),
        null_mut(),
    );
}

unsafe extern "C" fn vanished(bus: *mut GDBusConnection, _: *const c_char, _: gpointer) {
    if !bus.is_null() && PORTAL.with_borrow(|p| p.bus == bus) {
        reset(true)
    }
}

unsafe extern "C" fn disconnected(
    bus: *mut GDBusConnection,
    _: gboolean,
    _: *const GError,
    _: gpointer,
) {
    vanished(bus, null(), null_mut())
}

unsafe extern "C" fn opened(_: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let bus = g_dbus_connection_new_for_address_finish(result, null_mut());
    let active = QUITTING == 0 && PORTAL.with_borrow(|p| p.connecting == data.cast());
    g_object_unref(data.cast());
    let valid = !bus.is_null() && {
        let name = g_dbus_connection_get_unique_name(bus);
        !name.is_null() && *name == b':' as c_char && *name.add(1) != 0
    };
    if !active || !valid {
        if !bus.is_null() {
            g_dbus_connection_close(bus, null_mut(), None, null_mut());
            g_object_unref(bus.cast());
        }
        if active {
            reset(true)
        }
        return;
    }
    g_dbus_connection_set_exit_on_close(bus, 0);
    PORTAL.with_borrow_mut(|p| {
        g_object_unref(p.connecting.cast());
        p.connecting = null_mut();
        p.bus = bus;
        p.disconnect = g_signal_connect_data(
            bus.cast(),
            c"closed".as_ptr(),
            Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                disconnected as *const (),
            )),
            null_mut(),
            None,
            0,
        );
        p.watch = g_bus_watch_name_on_connection(
            bus,
            NAME.as_ptr(),
            G_BUS_NAME_WATCHER_FLAGS_AUTO_START,
            Some(appeared),
            Some(vanished),
            null_mut(),
            None,
        );
    });
}

// Looking up the session address may block, so do it on a GTask worker.
// No GTK or registration state crosses the thread boundary.
unsafe extern "C" fn discover(
    task: *mut GTask,
    _: gpointer,
    _: gpointer,
    cancel: *mut GCancellable,
) {
    let mut error = null_mut();
    let address = g_dbus_address_get_for_bus_sync(G_BUS_TYPE_SESSION, cancel, &mut error);
    if address.is_null() {
        g_task_return_error(task, error)
    } else {
        g_task_return_pointer(task, address.cast(), Some(g_free))
    }
}

unsafe extern "C" fn address_ready(_: *mut GObject, result: *mut GAsyncResult, _: gpointer) {
    let task = result.cast::<GTask>();
    let attempt = g_task_get_cancellable(task);
    let address = g_task_propagate_pointer(task, null_mut());
    if QUITTING == 0 && PORTAL.with_borrow(|p| p.connecting == attempt) {
        if address.is_null() {
            return reset(true);
        }
        g_dbus_connection_new_for_address(
            address.cast(),
            G_DBUS_CONNECTION_FLAGS_AUTHENTICATION_CLIENT
                | G_DBUS_CONNECTION_FLAGS_MESSAGE_BUS_CONNECTION,
            null_mut(),
            attempt,
            Some(opened),
            g_object_ref(attempt.cast()).cast(),
        );
    }
    g_free(address);
}

pub(in crate::linux) unsafe fn clear_portal_hotkeys() {
    reset(false);
    PORTAL.with_borrow_mut(|p| p.app = None);
}

pub(in crate::linux) unsafe fn configure_portal_hotkeys(app_id: *const c_char) {
    let id = (!app_id.is_null()).then(|| CStr::from_ptr(app_id).to_owned());
    if PORTAL.with_borrow(|p| p.app == id) {
        return;
    }
    clear_portal_hotkeys();
    PORTAL.with_borrow_mut(|p| p.app = id);
}

fn valid_key(modifiers: i32, key: &[u8]) -> bool {
    if modifiers & !15 != 0 {
        return false;
    }
    match key {
        [b'A'..=b'Z' | b'0'..=b'9'] => modifiers != 0,
        [b'F', b'1'..=b'9'] | [b'F', b'1', b'0'..=b'9'] | [b'F', b'2', b'0'..=b'4'] => true,
        _ => false,
    }
}

pub(in crate::linux) unsafe fn start_portal_hotkey(
    index: i32,
    modifiers: i32,
    key: *const c_char,
) -> i32 {
    if QUITTING != 0 || !(1..=0xbfff).contains(&index) || key.is_null() {
        return 0;
    }
    let bytes = CStr::from_ptr(key).to_bytes();
    if !valid_key(modifiers, bytes) {
        return 0;
    }
    let key = std::str::from_utf8(bytes).unwrap();
    let id = CString::new(format!("sharpite_{modifiers}_{key}")).unwrap();
    if PORTAL.with_borrow(|p| {
        p.app
            .as_ref()
            .is_none_or(|app| g_application_id_is_valid(app.as_ptr()) == 0)
            || p.keys.contains_key(&index)
            || p.keys.values().any(|k| k.id == id)
    }) {
        return 0;
    }
    let mut trigger = String::new();
    let mut desc = String::from("Application shortcut (");
    for (flag, value, label) in [
        (2, "CTRL+", "Ctrl+"),
        (1, "ALT+", "Alt+"),
        (4, "SHIFT+", "Shift+"),
        (8, "LOGO+", "Super+"),
    ] {
        if modifiers & flag != 0 {
            trigger.push_str(value);
            desc.push_str(label)
        }
    }
    if key.len() == 1 {
        trigger.push_str(&key.to_ascii_lowercase())
    } else {
        trigger.push_str(key)
    }
    let mut reg = Key::default();
    reg.index = index;
    reg.id = id;
    reg.trigger = CString::new(trigger).unwrap();
    reg.description = CString::new(format!("{desc}{key})")).unwrap();
    let reg = Rc::new(reg);
    let ready = PORTAL.with_borrow_mut(|p| {
        p.keys.insert(index, reg.clone());
        if !p.ready && p.bus.is_null() && p.connecting.is_null() {
            p.connecting = g_cancellable_new();
            let task = g_task_new(null_mut(), p.connecting, Some(address_ready), null_mut());
            g_task_run_in_thread(task, Some(discover));
            g_object_unref(task.cast());
        }
        p.ready
    });
    if ready {
        reg.create()
    }
    2
}

pub(in crate::linux) unsafe fn remove_portal_hotkey(index: i32) -> i32 {
    let Some(key) = PORTAL.with_borrow(|p| p.keys.get(&index).cloned()) else {
        return 0;
    };
    key.finish(None);
    1
}

#[cfg(test)]
mod tests {
    #[test]
    fn portal_accelerators_are_strict() {
        for key in ["F1", "F9", "F10", "F24"] {
            assert!(super::valid_key(0, key.as_bytes()))
        }
        for key in ["F0", "F01", "F25", "f5", "1", "a", "A", ""] {
            assert!(!super::valid_key(0, key.as_bytes()))
        }
        assert!(super::valid_key(1, b"A"));
        assert!(!super::valid_key(16, b"A"));
    }
}
