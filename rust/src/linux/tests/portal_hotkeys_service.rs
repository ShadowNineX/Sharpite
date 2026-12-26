use super::*;
use std::ffi::{c_char, CStr, CString};
use std::ptr::{null, null_mut};
const PORTAL: &CStr = c"org.freedesktop.portal.Desktop";
const SHORTCUTS: &CStr = c"org.freedesktop.portal.GlobalShortcuts";
const REQUEST: &CStr = c"org.freedesktop.portal.Request";
const SESSION: &CStr = c"org.freedesktop.portal.Session";
const REGISTRY: &CStr = c"org.freedesktop.host.portal.Registry";
const DESKTOP: &CStr = c"/org/freedesktop/portal/desktop";
const CONTROL: &CStr = c"org.sharpite.tests.GlobalShortcuts";
const INTERFACES: &CStr = c"<node><interface name='org.freedesktop.portal.GlobalShortcuts'><property name='version' type='u' access='read'/><method name='CreateSession'><arg type='a{sv}' direction='in'/><arg type='o' direction='out'/></method><method name='BindShortcuts'><arg type='o' direction='in'/><arg type='a(sa{sv})' direction='in'/><arg type='s' direction='in'/><arg type='a{sv}' direction='in'/><arg type='o' direction='out'/></method><signal name='Activated'><arg type='o'/><arg type='s'/><arg type='t'/><arg type='a{sv}'/></signal><signal name='Deactivated'><arg type='o'/><arg type='s'/><arg type='t'/><arg type='a{sv}'/></signal><signal name='ShortcutsChanged'><arg type='o'/><arg type='a(sa{sv})'/></signal></interface><interface name='org.freedesktop.portal.Request'><method name='Close'/><signal name='Response'><arg type='u'/><arg type='a{sv}'/></signal></interface><interface name='org.freedesktop.portal.Session'><method name='Close'/><signal name='Closed'><arg type='a{sv}'/></signal></interface><interface name='org.freedesktop.host.portal.Registry'><property name='version' type='u' access='read'/><method name='Register'><arg type='s' direction='in'/><arg type='a{sv}' direction='in'/></method></interface><interface name='org.sharpite.tests.GlobalShortcuts'><method name='ConfigureNext'><arg type='s' direction='in'/></method><method name='Inspect'><arg type='u' direction='out'/><arg type='u' direction='out'/><arg type='u' direction='out'/><arg type='u' direction='out'/><arg type='u' direction='out'/><arg type='u' direction='out'/><arg type='s' direction='out'/><arg type='s' direction='out'/></method><method name='Signal'><arg type='s' direction='in'/></method></interface></node>";
#[derive(Clone, Copy, PartialEq, Eq)]
enum Mode {
    Grant,
    CancelCreate,
    CancelBind,
    RejectBind,
    EmptyBind,
    HoldBind,
    GrantThenReject,
    GrantThenHold,
}
struct Session {
    path: CString,
    owner: CString,
    shortcut: Option<CString>,
    object: u32,
    mode: Mode,
}
static mut PORTAL_BUS: *mut GDBusConnection = null_mut();
static mut PEER_BUS: *mut GDBusConnection = null_mut();
static mut INFO: *mut GDBusNodeInfo = null_mut();
static mut SESSIONS: Vec<*mut Session> = Vec::new();
static mut LAST_SESSION: *mut Session = null_mut();
static mut PENDING_SESSION: *mut Session = null_mut();
static mut PENDING_PATH: *mut c_char = null_mut();
static mut PENDING_OBJECT: u32 = 0;
static mut NEXT_MODE: Mode = Mode::Grant;
static mut CREATES: u32 = 0;
static mut BINDS: u32 = 0;
static mut SESSION_CLOSES: u32 = 0;
static mut REQUEST_CLOSES: u32 = 0;
static mut LAST_TRIGGER: *mut c_char = null_mut();
static mut REGISTERED_SENDER: *mut c_char = null_mut();
static mut REQUIRE_REGISTRY: bool = false;
static mut TIMESTAMP: u64 = 0;
static mut REQUEST_VTABLE: GDBusInterfaceVTable = GDBusInterfaceVTable {
    method_call: Some(request_method),
    get_property: None,
    set_property: None,
    padding: [null_mut(); 8],
};
static mut SESSION_VTABLE: GDBusInterfaceVTable = GDBusInterfaceVTable {
    method_call: Some(session_method),
    get_property: None,
    set_property: None,
    padding: [null_mut(); 8],
};
static mut PORTAL_VTABLE: GDBusInterfaceVTable = GDBusInterfaceVTable {
    method_call: Some(portal_method),
    get_property: Some(get_version),
    set_property: None,
    padding: [null_mut(); 8],
};
static mut CONTROL_VTABLE: GDBusInterfaceVTable = GDBusInterfaceVTable {
    method_call: Some(control_method),
    get_property: None,
    set_property: None,
    padding: [null_mut(); 8],
};
static mut REGISTRY_VTABLE: GDBusInterfaceVTable = GDBusInterfaceVTable {
    method_call: Some(register_caller),
    get_property: Some(get_version),
    set_property: None,
    padding: [null_mut(); 8],
};
fn check(ok: bool, message: &str) {
    if !ok {
        eprintln!("Fake shortcut portal: {message}");
        std::process::exit(1);
    }
}
unsafe fn error_text(error: *mut GError) -> String {
    if error.is_null() {
        "unknown D-Bus error".into()
    } else {
        CStr::from_ptr((*error).message)
            .to_string_lossy()
            .into_owned()
    }
}
unsafe fn equal(a: *const c_char, b: *const c_char) -> bool {
    g_strcmp0(a, b) == 0
}
unsafe fn empty_details() -> *mut GVariant {
    g_variant_new_array(c"{sv}".as_ptr().cast(), null(), 0)
}
unsafe fn emit_signal(
    bus: *mut GDBusConnection,
    recipient: *const c_char,
    path: *const c_char,
    interface: &CStr,
    name: &CStr,
    parameters: *mut GVariant,
) {
    let mut error = null_mut();
    let ok = g_dbus_connection_emit_signal(
        bus,
        recipient,
        path,
        interface.as_ptr(),
        name.as_ptr(),
        parameters,
        &mut error,
    );
    if ok == 0 {
        check(false, &error_text(error));
    }
}
unsafe fn handle_path(
    sender: *const c_char,
    kind: &str,
    options: *mut GVariant,
    field: &CStr,
) -> CString {
    let mut token: *const c_char = null();
    check(
        g_variant_lookup(options, field.as_ptr(), c"&s".as_ptr(), &mut token) != 0
            && !token.is_null()
            && *token != 0,
        "missing handle token",
    );
    let owner = CStr::from_ptr(sender)
        .to_string_lossy()
        .strip_prefix(':')
        .unwrap_or("")
        .replace('.', "_");
    let path = CString::new(format!(
        "/org/freedesktop/portal/desktop/{kind}/{owner}/{}",
        CStr::from_ptr(token).to_string_lossy()
    ))
    .expect("path");
    check(
        g_variant_is_object_path(path.as_ptr()) != 0,
        "invalid handle token",
    );
    path
}
unsafe fn response(
    call: *mut GDBusMethodInvocation,
    owner: *const c_char,
    path: *const c_char,
    code: u32,
    details: *mut GVariant,
) {
    emit_signal(
        PORTAL_BUS,
        owner,
        path,
        REQUEST,
        c"Response",
        g_variant_new(c"(u@a{sv})".as_ptr(), code, details),
    );
    g_dbus_method_invocation_return_value(call, g_variant_new(c"(o)".as_ptr(), path));
}
unsafe fn close_session(session: *mut Session) {
    check(
        !session.is_null() && (*session).object != 0,
        "close requires an active session",
    );
    g_dbus_connection_unregister_object(PORTAL_BUS, (*session).object);
    (*session).object = 0;
}
unsafe fn close_request() {
    g_dbus_connection_unregister_object(PORTAL_BUS, PENDING_OBJECT);
    g_free(PENDING_PATH.cast());
    PENDING_PATH = null_mut();
    PENDING_OBJECT = 0;
    PENDING_SESSION = null_mut();
}
unsafe fn register_object(
    path: *const c_char,
    interface: &CStr,
    vtable: *const GDBusInterfaceVTable,
    data: gpointer,
) -> u32 {
    let mut error = null_mut();
    let id = g_dbus_connection_register_object(
        PORTAL_BUS,
        path,
        g_dbus_node_info_lookup_interface(INFO, interface.as_ptr()),
        vtable,
        data,
        None,
        &mut error,
    );
    if id == 0 {
        check(false, &error_text(error));
    }
    id
}
unsafe extern "C" fn caller_vanished(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    parameters: *mut GVariant,
    _: gpointer,
) {
    let (mut caller, mut previous, mut next): (*const c_char, *const c_char, *const c_char) =
        (null(), null(), null());
    g_variant_get(
        parameters,
        c"(&s&s&s)".as_ptr(),
        &mut caller,
        &mut previous,
        &mut next,
    );
    if *caller != b':' as c_char || *previous == 0 || *next != 0 {
        return;
    }
    if PENDING_OBJECT != 0 && equal(caller, (*PENDING_SESSION).owner.as_ptr()) {
        close_request();
    }
    for &session in &*(&raw const SESSIONS) {
        if (*session).object != 0 && equal(caller, (*session).owner.as_ptr()) {
            close_session(session);
        }
    }
}
unsafe extern "C" fn request_method(
    _: *mut GDBusConnection,
    sender: *const c_char,
    path: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *mut GVariant,
    call: *mut GDBusMethodInvocation,
    _: gpointer,
) {
    check(
        PENDING_OBJECT != 0
            && equal(sender, (*PENDING_SESSION).owner.as_ptr())
            && equal(path, PENDING_PATH),
        "request close received for a different caller or handle",
    );
    REQUEST_CLOSES += 1;
    g_dbus_method_invocation_return_value(call, null_mut());
    close_request();
}
unsafe extern "C" fn session_method(
    _: *mut GDBusConnection,
    sender: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *mut GVariant,
    call: *mut GDBusMethodInvocation,
    data: gpointer,
) {
    let session = data as *mut Session;
    check(
        equal(sender, (*session).owner.as_ptr()),
        "session close received for another caller",
    );
    SESSION_CLOSES += 1;
    g_dbus_method_invocation_return_value(call, null_mut());
    close_session(session);
}
unsafe fn new_builder(signature: &CStr) -> GVariantBuilder {
    let mut b: GVariantBuilder = std::mem::zeroed();
    g_variant_builder_init(&mut b, signature.as_ptr().cast());
    b
}
unsafe fn create_session(
    sender: *const c_char,
    parameters: *mut GVariant,
    call: *mut GDBusMethodInvocation,
) {
    let options = g_variant_get_child_value(parameters, 0);
    let request = handle_path(sender, "request", options, c"handle_token");
    let mut mode = NEXT_MODE;
    NEXT_MODE = Mode::Grant;
    if mode == Mode::GrantThenReject || mode == Mode::GrantThenHold {
        NEXT_MODE = if mode == Mode::GrantThenHold {
            Mode::HoldBind
        } else {
            Mode::RejectBind
        };
        mode = Mode::Grant;
    }
    CREATES += 1;
    if mode == Mode::CancelCreate {
        response(call, sender, request.as_ptr(), 1, empty_details());
        g_variant_unref(options);
        return;
    }
    let path = handle_path(sender, "session", options, c"session_handle_token");
    let session = Box::into_raw(Box::new(Session {
        path,
        owner: CStr::from_ptr(sender).to_owned(),
        shortcut: None,
        object: 0,
        mode,
    }));
    (*session).object = register_object(
        (*session).path.as_ptr(),
        SESSION,
        &raw const SESSION_VTABLE,
        session.cast(),
    );
    (&mut *(&raw mut SESSIONS)).push(session);
    let mut details = new_builder(c"a{sv}");
    g_variant_builder_add(
        &mut details,
        c"{sv}".as_ptr(),
        c"session_handle".as_ptr(),
        g_variant_new_string((*session).path.as_ptr()),
    );
    response(
        call,
        sender,
        request.as_ptr(),
        0,
        g_variant_builder_end(&mut details),
    );
    g_variant_unref(options);
}
unsafe fn get_session(path: *const c_char) -> *mut Session {
    for &session in &*(&raw const SESSIONS) {
        if equal(path, (*session).path.as_ptr()) {
            return session;
        }
    }
    null_mut()
}
unsafe fn binding_result(session: *mut Session, granted: bool) -> *mut GVariant {
    let mut shortcuts = new_builder(c"a(sa{sv})");
    if granted {
        let mut binding = new_builder(c"a{sv}");
        g_variant_builder_add(
            &mut binding,
            c"{sv}".as_ptr(),
            c"trigger_description".as_ptr(),
            g_variant_new_string(c"Fixture trigger".as_ptr()),
        );
        g_variant_builder_add(
            &mut shortcuts,
            c"(s@a{sv})".as_ptr(),
            (*session).shortcut.as_ref().unwrap().as_ptr(),
            g_variant_builder_end(&mut binding),
        );
    }
    let mut details = new_builder(c"a{sv}");
    g_variant_builder_add(
        &mut details,
        c"{sv}".as_ptr(),
        c"shortcuts".as_ptr(),
        g_variant_builder_end(&mut shortcuts),
    );
    g_variant_builder_end(&mut details)
}
unsafe fn bind_shortcuts(
    sender: *const c_char,
    parameters: *mut GVariant,
    call: *mut GDBusMethodInvocation,
) {
    let (mut path, mut parent): (*const c_char, *const c_char) = (null(), null());
    let (mut requested, mut options): (*mut GVariant, *mut GVariant) = (null_mut(), null_mut());
    g_variant_get(
        parameters,
        c"(&o@a(sa{sv})&s@a{sv})".as_ptr(),
        &mut path,
        &mut requested,
        &mut parent,
        &mut options,
    );
    let session = get_session(path);
    check(
        !session.is_null()
            && (*session).object != 0
            && equal((*session).owner.as_ptr(), sender)
            && (*session).shortcut.is_none(),
        "bind requires an active, unbound session owned by the caller",
    );
    check(
        g_variant_n_children(requested) == 1,
        "expected exactly one shortcut in a session",
    );
    let (mut shortcut, mut fields): (*mut c_char, *mut GVariant) = (null_mut(), null_mut());
    g_variant_get_child(
        requested,
        0,
        c"(s@a{sv})".as_ptr(),
        &mut shortcut,
        &mut fields,
    );
    let (mut description, mut trigger): (*const c_char, *const c_char) = (null(), null());
    check(
        !shortcut.is_null()
            && *shortcut != 0
            && g_variant_lookup(
                fields,
                c"description".as_ptr(),
                c"&s".as_ptr(),
                &mut description,
            ) != 0
            && !description.is_null()
            && *description != 0
            && g_variant_lookup(
                fields,
                c"preferred_trigger".as_ptr(),
                c"&s".as_ptr(),
                &mut trigger,
            ) != 0
            && !trigger.is_null()
            && *trigger != 0,
        "expected shortcut metadata",
    );
    (*session).shortcut = Some(CStr::from_ptr(shortcut).to_owned());
    g_free(shortcut.cast());
    g_free(LAST_TRIGGER.cast());
    LAST_TRIGGER = g_strdup(trigger);
    LAST_SESSION = session;
    BINDS += 1;
    let request = handle_path(sender, "request", options, c"handle_token");
    if (*session).mode == Mode::HoldBind {
        check(
            PENDING_OBJECT == 0,
            "fixture only holds one request at a time",
        );
        PENDING_SESSION = session;
        PENDING_PATH = g_strdup(request.as_ptr());
        PENDING_OBJECT =
            register_object(PENDING_PATH, REQUEST, &raw const REQUEST_VTABLE, null_mut());
        g_dbus_method_invocation_return_value(call, g_variant_new(c"(o)".as_ptr(), PENDING_PATH));
    } else if (*session).mode == Mode::CancelBind || (*session).mode == Mode::RejectBind {
        response(
            call,
            sender,
            request.as_ptr(),
            if (*session).mode == Mode::CancelBind {
                1
            } else {
                2
            },
            empty_details(),
        );
    } else {
        response(
            call,
            sender,
            request.as_ptr(),
            0,
            binding_result(session, (*session).mode == Mode::Grant),
        );
    }
    g_variant_unref(fields);
    g_variant_unref(requested);
    g_variant_unref(options);
}
unsafe extern "C" fn portal_method(
    _: *mut GDBusConnection,
    sender: *const c_char,
    _: *const c_char,
    _: *const c_char,
    name: *const c_char,
    parameters: *mut GVariant,
    call: *mut GDBusMethodInvocation,
    _: gpointer,
) {
    check(
        !REQUIRE_REGISTRY || (!REGISTERED_SENDER.is_null() && equal(sender, REGISTERED_SENDER)),
        "portal call must use the connection registered with the Registry",
    );
    if equal(name, c"CreateSession".as_ptr()) {
        create_session(sender, parameters, call);
    } else {
        bind_shortcuts(sender, parameters, call);
    }
}
unsafe extern "C" fn get_version(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *mut *mut GError,
    _: gpointer,
) -> *mut GVariant {
    g_variant_new_uint32(1)
}
unsafe fn signal_shortcut(action: *const c_char) {
    let mut action = CStr::from_ptr(action).to_bytes();
    if action == b"complete-pending" {
        check(
            PENDING_OBJECT != 0 && !PENDING_SESSION.is_null() && (*PENDING_SESSION).object != 0,
            "complete an active pending fixture binding",
        );
        emit_signal(
            PORTAL_BUS,
            (*PENDING_SESSION).owner.as_ptr(),
            PENDING_PATH,
            REQUEST,
            c"Response",
            g_variant_new(
                c"(u@a{sv})".as_ptr(),
                0u32,
                binding_result(PENDING_SESSION, true),
            ),
        );
        close_request();
        return;
    }
    let mut session = LAST_SESSION;
    if let Some(rest) = action.strip_prefix(b"prior-") {
        let sessions = &*(&raw const SESSIONS);
        check(sessions.len() >= 2, "a prior session exists for the batch");
        session = sessions[sessions.len() - 2];
        check((*session).object != 0, "the prior session is active");
        action = rest;
    }
    check(
        !session.is_null() && (*session).shortcut.is_some(),
        "signals require a bound test session",
    );
    if action == b"revoked" {
        emit_signal(
            PORTAL_BUS,
            (*session).owner.as_ptr(),
            (*session).path.as_ptr(),
            SESSION,
            c"Closed",
            g_variant_new(c"(@a{sv})".as_ptr(), empty_details()),
        );
        close_session(session);
        return;
    }
    if action == b"removed-binding" {
        emit_signal(
            PORTAL_BUS,
            (*session).owner.as_ptr(),
            DESKTOP.as_ptr(),
            SHORTCUTS,
            c"ShortcutsChanged",
            g_variant_new(
                c"(o@a(sa{sv}))".as_ptr(),
                (*session).path.as_ptr(),
                g_variant_new_array(c"(sa{sv})".as_ptr().cast(), null(), 0),
            ),
        );
        return;
    }
    let foreign = action == b"foreign-sender";
    let path = if action == b"different-session" {
        c"/org/freedesktop/portal/desktop/session/fixture/other".as_ptr()
    } else {
        (*session).path.as_ptr()
    };
    let shortcut = if action == b"different-shortcut" {
        c"unknown-shortcut".as_ptr()
    } else {
        (*session).shortcut.as_ref().unwrap().as_ptr()
    };
    let edge = if action == b"released" {
        c"Deactivated"
    } else {
        c"Activated"
    };
    TIMESTAMP += 1;
    emit_signal(
        if foreign { PEER_BUS } else { PORTAL_BUS },
        (*session).owner.as_ptr(),
        DESKTOP.as_ptr(),
        SHORTCUTS,
        edge,
        g_variant_new(
            c"(ost@a{sv})".as_ptr(),
            path,
            shortcut,
            TIMESTAMP,
            empty_details(),
        ),
    );
}
unsafe extern "C" fn control_method(
    _: *mut GDBusConnection,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    name: *const c_char,
    parameters: *mut GVariant,
    call: *mut GDBusMethodInvocation,
    _: gpointer,
) {
    if equal(name, c"Inspect".as_ptr()) {
        let active = (&*(&raw const SESSIONS))
            .iter()
            .filter(|s| (***s).object != 0)
            .count() as u32;
        let trigger = if LAST_TRIGGER.is_null() {
            c"".as_ptr()
        } else {
            LAST_TRIGGER
        };
        let shortcut = if LAST_SESSION.is_null() {
            c"".as_ptr()
        } else {
            (*LAST_SESSION)
                .shortcut
                .as_ref()
                .map_or(c"".as_ptr(), |s| s.as_ptr())
        };
        g_dbus_method_invocation_return_value(
            call,
            g_variant_new(
                c"(uuuuuuss)".as_ptr(),
                CREATES,
                BINDS,
                SESSION_CLOSES,
                REQUEST_CLOSES,
                active,
                (!REGISTERED_SENDER.is_null()) as u32,
                trigger,
                shortcut,
            ),
        );
        return;
    }
    let mut argument: *const c_char = null();
    g_variant_get(parameters, c"(&s)".as_ptr(), &mut argument);
    if equal(name, c"Signal".as_ptr()) {
        signal_shortcut(argument);
    } else {
        NEXT_MODE = match CStr::from_ptr(argument).to_bytes() {
            b"grant" => Mode::Grant,
            b"cancel-create" => Mode::CancelCreate,
            b"cancel-bind" => Mode::CancelBind,
            b"reject-bind" => Mode::RejectBind,
            b"empty-bind" => Mode::EmptyBind,
            b"hold-bind" => Mode::HoldBind,
            b"grant-then-reject" => Mode::GrantThenReject,
            b"grant-then-hold" => Mode::GrantThenHold,
            _ => {
                check(false, "unknown fixture mode");
                Mode::Grant
            }
        };
    }
    g_dbus_method_invocation_return_value(call, null_mut());
}
unsafe extern "C" fn register_caller(
    _: *mut GDBusConnection,
    sender: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    parameters: *mut GVariant,
    call: *mut GDBusMethodInvocation,
    _: gpointer,
) {
    let mut app: *const c_char = null();
    let mut options: *mut GVariant = null_mut();
    g_variant_get(parameters, c"(&s@a{sv})".as_ptr(), &mut app, &mut options);
    check(
        REGISTERED_SENDER.is_null()
            && CREATES == 0
            && equal(app, g_getenv(c"SHARPITE_PORTAL_TEST_APP".as_ptr())),
        "register the correct fixture app ID exactly once before portal use",
    );
    REGISTERED_SENDER = g_strdup(sender);
    g_variant_unref(options);
    g_dbus_method_invocation_return_value(call, null_mut());
}
pub(super) unsafe fn run(args: &[String]) -> i32 {
    let bus = g_getenv(c"SHARPITE_PORTAL_TEST_BUS".as_ptr());
    check(
        !bus.is_null() && *bus != 0 && equal(bus, g_getenv(c"DBUS_SESSION_BUS_ADDRESS".as_ptr())),
        "run the fixture on the private bus created by the test script",
    );
    REQUIRE_REGISTRY = args.get(1).is_some_and(|s| s == "registry");
    NEXT_MODE = Mode::Grant;
    let mut error = null_mut();
    INFO = g_dbus_node_info_new_for_xml(INTERFACES.as_ptr(), &mut error);
    if INFO.is_null() {
        check(false, &error_text(error));
    }
    PORTAL_BUS = g_bus_get_sync(G_BUS_TYPE_SESSION, null_mut(), &mut error);
    if PORTAL_BUS.is_null() {
        check(false, &error_text(error));
    }
    PEER_BUS = g_dbus_connection_new_for_address_sync(
        bus,
        G_DBUS_CONNECTION_FLAGS_AUTHENTICATION_CLIENT
            | G_DBUS_CONNECTION_FLAGS_MESSAGE_BUS_CONNECTION,
        null_mut(),
        null_mut(),
        &mut error,
    );
    if PEER_BUS.is_null() {
        check(false, &error_text(error));
    }
    g_dbus_connection_signal_subscribe(
        PORTAL_BUS,
        c"org.freedesktop.DBus".as_ptr(),
        c"org.freedesktop.DBus".as_ptr(),
        c"NameOwnerChanged".as_ptr(),
        c"/org/freedesktop/DBus".as_ptr(),
        null(),
        G_DBUS_SIGNAL_FLAGS_NONE,
        Some(caller_vanished),
        null_mut(),
        None,
    );
    register_object(
        DESKTOP.as_ptr(),
        SHORTCUTS,
        &raw const PORTAL_VTABLE,
        null_mut(),
    );
    register_object(
        DESKTOP.as_ptr(),
        CONTROL,
        &raw const CONTROL_VTABLE,
        null_mut(),
    );
    if REQUIRE_REGISTRY {
        register_object(
            DESKTOP.as_ptr(),
            REGISTRY,
            &raw const REGISTRY_VTABLE,
            null_mut(),
        );
    }
    let reply = g_dbus_connection_call_sync(
        PORTAL_BUS,
        c"org.freedesktop.DBus".as_ptr(),
        c"/org/freedesktop/DBus".as_ptr(),
        c"org.freedesktop.DBus".as_ptr(),
        c"RequestName".as_ptr(),
        g_variant_new(c"(su)".as_ptr(), PORTAL.as_ptr(), 4u32),
        c"(u)".as_ptr().cast(),
        G_DBUS_CALL_FLAGS_NONE,
        3000,
        null_mut(),
        &mut error,
    );
    if reply.is_null() {
        check(false, &error_text(error));
    }
    let mut acquired: u32 = 0;
    g_variant_get(reply, c"(u)".as_ptr(), &mut acquired);
    g_variant_unref(reply);
    check(
        acquired == 1,
        "could not own the portal name on the private bus",
    );
    let main_loop = g_main_loop_new(null_mut(), 0);
    g_main_loop_run(main_loop);
    g_main_loop_unref(main_loop);
    0
}
