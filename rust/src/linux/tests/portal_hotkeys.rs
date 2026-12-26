use super::super::window::*;
use super::*;
use std::ffi::{c_char, c_void, CStr, CString};
use std::ptr::{null, null_mut};

const PORTAL: &[u8] = b"org.freedesktop.portal.Desktop\0";
const DESKTOP: &[u8] = b"/org/freedesktop/portal/desktop\0";
const CONTROL: &[u8] = b"org.sharpite.tests.GlobalShortcuts\0";
#[derive(Clone, Copy, Default)]
struct PortalState {
    creates: u32,
    binds: u32,
    session_closes: u32,
    request_closes: u32,
    active: u32,
    registered: u32,
}
struct ShortcutEvent {
    index: i32,
    kind: i32,
    result: String,
}
static mut EVENTS_LOG: Vec<ShortcutEvent> = Vec::new();
static mut READ_EVENT: usize = 0;
static mut BUS: *mut GDBusConnection = null_mut();
fn check(ok: bool, description: &str) {
    if !ok {
        eprintln!("FAIL: {description}");
        std::process::exit(1);
    }
}
unsafe extern "C" fn event(id: i32, kind: i32, value: *const c_char, source: *const c_char) -> i32 {
    if ![
        SP_HOTKEY,
        SP_HOTKEY_RELEASED,
        SP_HOTKEY_PORTAL_BOUND,
        SP_HOTKEY_PORTAL_CLOSED,
    ]
    .contains(&kind)
    {
        return 0;
    }
    let log = &mut *(&raw mut EVENTS_LOG);
    check(
        id == 0 && !value.is_null() && log.len() < 32,
        "valid shortcut event payload",
    );
    let mut end = null_mut();
    let index = g_ascii_strtoll(value, &mut end, 10);
    check(
        index > 0 && index <= 0xbfff && !end.is_null() && *end == 0,
        "event includes a decimal registration index",
    );
    let result = if source.is_null() {
        String::new()
    } else {
        CStr::from_ptr(source)
            .to_string_lossy()
            .chars()
            .take(31)
            .collect()
    };
    log.push(ShortcutEvent {
        index: index as i32,
        kind,
        result,
    });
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
unsafe fn pump(ms: u32) {
    let until = g_get_monotonic_time() + i64::from(ms) * 1000;
    loop {
        while g_main_context_iteration(null_mut(), 0) != 0 {}
        g_usleep(2000);
        if g_get_monotonic_time() >= until {
            break;
        }
    }
}
unsafe fn call_fixture(
    method: &CStr,
    parameters: *mut GVariant,
    signature: &CStr,
) -> *mut GVariant {
    let ty = g_variant_type_new(signature.as_ptr());
    let mut error: *mut GError = null_mut();
    let reply = g_dbus_connection_call_sync(
        BUS,
        PORTAL.as_ptr().cast(),
        DESKTOP.as_ptr().cast(),
        CONTROL.as_ptr().cast(),
        method.as_ptr(),
        parameters,
        ty,
        G_DBUS_CALL_FLAGS_NO_AUTO_START,
        3000,
        null_mut(),
        &mut error,
    );
    g_variant_type_free(ty);
    if reply.is_null() {
        let message = if error.is_null() {
            "D-Bus call failed".into()
        } else {
            CStr::from_ptr((*error).message)
                .to_string_lossy()
                .into_owned()
        };
        check(false, &message);
    }
    reply
}
unsafe fn cs(s: &str) -> CString {
    CString::new(s).expect("fixture literal")
}
unsafe fn control(method: &str, argument: &str) {
    let m = cs(method);
    let a = cs(argument);
    let reply = call_fixture(
        &m,
        g_variant_new(b"(s)\0".as_ptr().cast(), a.as_ptr()),
        c"()",
    );
    g_variant_unref(reply);
}
unsafe fn inspect(expected_trigger: Option<&str>, expected_shortcut: Option<&str>) -> PortalState {
    let result = call_fixture(c"Inspect", null_mut(), c"(uuuuuuss)");
    let mut state = PortalState::default();
    let (mut trigger, mut shortcut): (*const c_char, *const c_char) = (null(), null());
    g_variant_get(
        result,
        b"(uuuuuu&s&s)\0".as_ptr().cast(),
        &mut state.creates,
        &mut state.binds,
        &mut state.session_closes,
        &mut state.request_closes,
        &mut state.active,
        &mut state.registered,
        &mut trigger,
        &mut shortcut,
    );
    if let Some(expected) = expected_trigger {
        check(
            CStr::from_ptr(trigger).to_bytes() == expected.as_bytes(),
            "portal receives the expected preferred trigger",
        );
    }
    if let Some(expected) = expected_shortcut {
        check(
            CStr::from_ptr(shortcut).to_bytes() == expected.as_bytes(),
            "portal receives the expected stable shortcut ID",
        );
    }
    g_variant_unref(result);
    state
}
unsafe fn wait_state(
    binds: u32,
    session_closes: u32,
    request_closes: u32,
    active: u32,
) -> PortalState {
    for _ in 0..120 {
        pump(20);
        let state = inspect(None, None);
        if state.binds == binds
            && state.session_closes >= session_closes
            && state.request_closes >= request_closes
            && state.active == active
        {
            return state;
        }
    }
    let actual = inspect(None, None);
    eprintln!(
        "Portal state: {} creates, {} binds, {} session closes, {} request closes, {} active",
        actual.creates, actual.binds, actual.session_closes, actual.request_closes, actual.active
    );
    check(
        false,
        "the portal reaches the expected binding and cleanup state",
    );
    actual
}
unsafe fn start(index: i32, modifiers: i32, key: &str, mode: &str) {
    control("ConfigureNext", mode);
    let key = cs(key);
    check(
        sp_hotkey(index, modifiers, key.as_ptr()) == 2,
        "portal registration reports an asynchronous request",
    );
}
unsafe fn expect(kind: i32, index: i32, result: &str) {
    for _ in 0..120 {
        if (&*(&raw const EVENTS_LOG)).len() > READ_EVENT {
            break;
        }
        pump(20);
    }
    let log = &*(&raw const EVENTS_LOG);
    check(log.len() > READ_EVENT, "the expected portal event arrived");
    let record = &log[READ_EVENT];
    READ_EVENT += 1;
    if record.kind != kind || record.index != index || record.result != result {
        eprintln!(
            "Observed event {} for slot {}, with status '{}'",
            record.kind, record.index, record.result
        );
        check(
            false,
            "portal event ordering, registration index and status",
        );
    }
}
unsafe fn no_event(description: &str) {
    pump(75);
    check((&*(&raw const EVENTS_LOG)).len() == READ_EVENT, description);
}

pub(super) unsafe fn run(args: &[String]) -> i32 {
    let bus = g_getenv(b"SHARPITE_PORTAL_TEST_BUS\0".as_ptr().cast());
    let display = g_getenv(b"SHARPITE_PORTAL_TEST_DISPLAY\0".as_ptr().cast());
    check(
        !bus.is_null()
            && *bus != 0
            && g_strcmp0(bus, g_getenv(b"DBUS_SESSION_BUS_ADDRESS\0".as_ptr().cast())) == 0,
        "use only the private D-Bus session created by the script",
    );
    check(
        !display.is_null()
            && *display != 0
            && g_strcmp0(display, g_getenv(b"DISPLAY\0".as_ptr().cast())) == 0,
        "use only the private Xvfb display created by the script",
    );
    let mut error: *mut GError = null_mut();
    BUS = g_bus_get_sync(G_BUS_TYPE_SESSION, null_mut(), &mut error);
    if BUS.is_null() {
        let message = if error.is_null() {
            "D-Bus connection failed".into()
        } else {
            CStr::from_ptr((*error).message)
                .to_string_lossy()
                .into_owned()
        };
        check(false, &message);
    }
    check(
        sp_init(Some(event), Some(asset), Some(upload)) != 0,
        "initialize native GTK",
    );
    check(
        sp_use_hotkey_portal(g_getenv(b"SHARPITE_PORTAL_TEST_APP\0".as_ptr().cast())) != 0,
        "select the portal for this Wayland session",
    );
    check(
        sp_hotkey(0, 6, c"F10".as_ptr()) == 0 && sp_hotkey(1, 0, c"J".as_ptr()) == 0,
        "invalid shortcut requests never reach the portal",
    );
    start(1, 6, "F10", "grant");
    check(
        sp_hotkey(1, 6, c"F11".as_ptr()) == 0,
        "reject a duplicate pending registration index",
    );
    expect(SP_HOTKEY_PORTAL_BOUND, 1, "bound");
    let mut state = inspect(Some("CTRL+SHIFT+F10"), Some("sharpite_6_F10"));
    let registry = args.get(1).is_some_and(|s| s == "registry");
    check(
        state.creates == 1
            && state.binds == 1
            && state.active == 1
            && state.registered == registry as u32,
        "fast replies bound one session and selected the expected Registry behavior",
    );
    for action in [
        "different-session",
        "different-shortcut",
        "foreign-sender",
        "released",
    ] {
        control("Signal", action);
    }
    no_event("ignore signal variants outside the active press/release pair");
    control("Signal", "pressed");
    control("Signal", "pressed");
    expect(SP_HOTKEY, 1, "");
    no_event("duplicate activation produces no second press");
    control("Signal", "released");
    control("Signal", "released");
    expect(SP_HOTKEY_RELEASED, 1, "");
    no_event("duplicate deactivation produces no second release");
    control("Signal", "pressed");
    expect(SP_HOTKEY, 1, "");
    control("Signal", "revoked");
    expect(SP_HOTKEY_PORTAL_CLOSED, 1, "");
    control("Signal", "released");
    no_event("session closure emits revocation and discards a pending release");
    start(2, 9, "J", "grant");
    expect(SP_HOTKEY_PORTAL_BOUND, 2, "bound");
    state = inspect(Some("ALT+LOGO+j"), Some("sharpite_9_J"));
    control("Signal", "removed-binding");
    expect(SP_HOTKEY_PORTAL_CLOSED, 2, "");
    state = wait_state(
        state.binds,
        state.session_closes + 1,
        state.request_closes,
        0,
    );
    start(3, 6, "F10", "cancel-create");
    expect(SP_HOTKEY_PORTAL_BOUND, 3, "cancelled");
    check(
        inspect(None, None).binds == state.binds,
        "cancelled CreateSession never calls BindShortcuts",
    );
    start(4, 6, "F10", "cancel-bind");
    expect(SP_HOTKEY_PORTAL_BOUND, 4, "cancelled");
    state = wait_state(
        state.binds + 1,
        state.session_closes + 1,
        state.request_closes,
        0,
    );
    start(5, 6, "F10", "reject-bind");
    expect(SP_HOTKEY_PORTAL_BOUND, 5, "unavailable");
    state = wait_state(
        state.binds + 1,
        state.session_closes + 1,
        state.request_closes,
        0,
    );
    start(6, 6, "F10", "empty-bind");
    expect(SP_HOTKEY_PORTAL_BOUND, 6, "unavailable");
    state = wait_state(
        state.binds + 1,
        state.session_closes + 1,
        state.request_closes,
        0,
    );
    start(7, 6, "F10", "hold-bind");
    state = wait_state(
        state.binds + 1,
        state.session_closes,
        state.request_closes,
        1,
    );
    check(
        sp_hotkey(7, 0, null()) == 1 && sp_hotkey(7, 0, null()) == 0,
        "unregister and forget a pending request",
    );
    state = wait_state(
        state.binds,
        state.session_closes + 1,
        state.request_closes + 1,
        0,
    );
    control("Signal", "pressed");
    no_event("pending removal closes both request and session without a shortcut callback");
    start(8, 6, "F10", "grant");
    expect(SP_HOTKEY_PORTAL_BOUND, 8, "bound");
    control("Signal", "pressed");
    expect(SP_HOTKEY, 8, "");
    check(
        sp_hotkey(8, 0, null()) == 1,
        "unregister an active shortcut",
    );
    state = wait_state(
        state.binds + 1,
        state.session_closes + 1,
        state.request_closes,
        0,
    );
    control("Signal", "released");
    no_event("explicit removal closes the session without a late release");
    start(9, 6, "F10", "grant");
    expect(SP_HOTKEY_PORTAL_BOUND, 9, "bound");
    sp_quit();
    sp_run();
    wait_state(
        state.binds + 1,
        state.session_closes,
        state.request_closes,
        0,
    );
    no_event("native quit releases the remaining session on peer disconnect without a callback");
    println!(
        "PASS: {} portal replies, binding scope, press/release, revocation and teardown.",
        if registry {
            "registered identity"
        } else {
            "legacy identity"
        }
    );
    0
}
