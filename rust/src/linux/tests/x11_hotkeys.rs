use super::super::window::*;
use super::*;
use std::ffi::{c_char, c_void};
use std::ptr::{null, null_mut};

static mut PRESSES: [i32; 4] = [0; 4];
static mut RELEASES: [i32; 4] = [0; 4];
static mut UNREGISTER_DURING: i32 = 0;

fn check(ok: bool, description: &str) {
    if !ok {
        eprintln!("FAIL: {description}");
        std::process::exit(1);
    }
}
unsafe extern "C" fn event(id: i32, kind: i32, value: *const c_char, source: *const c_char) -> i32 {
    if kind == SP_HOTKEY || kind == SP_HOTKEY_RELEASED {
        check(
            id == 0 && !value.is_null() && source.is_null(),
            "native shortcut event payload",
        );
        let index = libc::atoi(value);
        check(index > 0 && index < 4, "native shortcut registration ID");
        let slot = index as usize;
        if kind == SP_HOTKEY {
            PRESSES[slot] += 1;
        } else {
            RELEASES[slot] += 1;
            check(
                RELEASES[slot] <= PRESSES[slot],
                "the release follows a delivered press",
            );
        }
        if UNREGISTER_DURING == kind && index == 3 {
            check(
                sp_hotkey(index, 0, null()) != 0,
                "unregister the final shortcut from its callback",
            );
        }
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
unsafe fn pump(ms: u32) {
    let deadline = g_get_monotonic_time() + i64::from(ms) * 1000;
    loop {
        while g_main_context_iteration(null_mut(), 0) != 0 {}
        g_usleep(2000);
        if g_get_monotonic_time() >= deadline {
            break;
        }
    }
}
unsafe fn reserve(display: *mut GdkDisplay, code: u8, modifiers: u32) -> i32 {
    let x = gdk_x11_display_get_xdisplay(display);
    gdk_x11_display_error_trap_push(display);
    XGrabKey(
        x,
        code as i32,
        modifiers,
        XDefaultRootWindow(x),
        0,
        GrabModeAsync as i32,
        GrabModeAsync as i32,
    );
    gdk_x11_display_error_trap_pop(display)
}
unsafe fn release(x: *mut Display, code: u8, modifiers: u32) {
    XUngrabKey(x, code as i32, modifiers, XDefaultRootWindow(x));
    XSync(x, 0);
}
unsafe fn fake_key(x: *mut Display, symbol: KeySym, down: bool) {
    let code = XKeysymToKeycode(x, symbol);
    check(
        code != 0 && XTestFakeKeyEvent(x, code as u32, down as i32, 0) != 0,
        "dispatch the fixture's exact key",
    );
}
unsafe fn press_chord(x: *mut Display, first: KeySym, second: KeySym, key: KeySym, hold: u32) {
    fake_key(x, first, true);
    fake_key(x, second, true);
    fake_key(x, key, true);
    XSync(x, 0);
    pump(hold);
}
unsafe fn release_chord(x: *mut Display, first: KeySym, second: KeySym, key: KeySym) {
    fake_key(x, key, false);
    fake_key(x, second, false);
    fake_key(x, first, false);
    XSync(x, 0);
    pump(30);
}
unsafe fn chord(x: *mut Display, first: KeySym, second: KeySym, key: KeySym, hold: u32) {
    press_chord(x, first, second, key, hold);
    release_chord(x, first, second, key);
}

pub(super) unsafe fn run(args: &[String]) -> i32 {
    let private = g_getenv(b"SHARPITE_HOTKEY_TEST_DISPLAY\0".as_ptr().cast());
    check(
        !private.is_null()
            && *private != 0
            && g_strcmp0(private, g_getenv(b"DISPLAY\0".as_ptr().cast())) == 0,
        "run only on the private Xvfb display created by the test script",
    );
    let mode = args.get(1).map(String::as_str).unwrap_or("system");
    if mode == "chromium-container" {
        check(sp_chromium_mode() != 0, "select Chromium GTK container");
    }
    check(
        sp_init(Some(event), Some(asset), Some(upload)) != 0,
        "initialize the native GTK adapter",
    );
    let active = gdk_display_get_default();
    check(
        !active.is_null()
            && g_type_check_instance_is_a(active.cast(), gdk_x11_display_get_type()) != 0,
        "check GTK selected X11",
    );
    if mode == "wayland-session" {
        check(
            sp_hotkey(1, 6, b"F10\0".as_ptr().cast()) == 0,
            "an X11 fallback in a Wayland session cannot register",
        );
        println!("PASS: Wayland session rejected the X11 fallback shortcut.");
        return 0;
    }
    check(
        sp_use_hotkey_portal(b"org.sharpite.HotkeyProbe\0".as_ptr().cast()) == 0,
        "native X11 continues to use passive grabs",
    );
    let competitor = gdk_display_open(private);
    check(
        !competitor.is_null() && competitor != active && active == gdk_display_get_default(),
        "open a second X client without replacing Sharpite's GTK display",
    );
    let x = gdk_x11_display_get_xdisplay(competitor);
    let (mut event_base, mut error_base, mut major, mut minor) = (0, 0, 0, 0);
    check(
        XTestQueryExtension(x, &mut event_base, &mut error_base, &mut major, &mut minor) != 0,
        "require XTEST on the private display",
    );
    let root = XDefaultRootWindow(x);
    let peer = XCreateSimpleWindow(x, root, 0, 0, 160, 90, 0, 0, 0);
    XSelectInput(x, peer, (KeyPressMask | KeyReleaseMask) as libc::c_long);
    XMapWindow(x, peer);
    XSetInputFocus(x, peer, RevertToParent as i32, CurrentTime as _);
    XSync(x, 0);
    pump(30);
    let code = XKeysymToKeycode(x, XK_F10 as KeySym);
    let base = ControlMask | ShiftMask;
    let num = XkbKeysymToModifiers(x, XK_Num_Lock as KeySym);
    check(
        code != 0 && num != 0 && reserve(competitor, code, base | LockMask) == 0,
        "reserve one lock variant in another client",
    );
    check(
        sp_hotkey(1, 6, b"F10\0".as_ptr().cast()) == 0,
        "registration fails when only the Caps Lock variant collides",
    );
    check(
        reserve(competitor, code, base) == 0
            && reserve(competitor, code, base | num) == 0
            && reserve(competitor, code, base | LockMask | num) == 0,
        "collision rolls back the other lock variants",
    );
    for mask in [base, base | LockMask, base | num, base | LockMask | num] {
        release(x, code, mask);
    }
    let adapter = gdk_x11_display_get_xdisplay(active);
    let mut supported = 0;
    let initial = XkbGetDetectableAutoRepeat(adapter, &mut supported);
    if supported != 0 {
        check(
            XkbSetDetectableAutoRepeat(adapter, 1, null_mut()) != 0,
            "enable detectable repeat on the fixture connection",
        );
    }
    check(
        sp_hotkey(1, 6, b"F10\0".as_ptr().cast()) != 0
            && sp_hotkey(2, 9, b"J\0".as_ptr().cast()) != 0,
        "register Ctrl+Shift+F10 and Alt+Super+J",
    );
    check(
        sp_hotkey(1, 2, b"F11\0".as_ptr().cast()) == 0
            && sp_hotkey(3, 6, b"F10\0".as_ptr().cast()) == 0
            && sp_hotkey(3, 0, b"J\0".as_ptr().cast()) == 0,
        "reject duplicate IDs, duplicate chords and bare letters",
    );
    check(
        reserve(competitor, code, base | LockMask | num) == BadAccess as i32,
        "one client owns the registered lock variants",
    );
    fake_key(x, XK_F10 as _, true);
    fake_key(x, XK_F10 as _, false);
    XSync(x, 0);
    let mut unmodified: XEvent = std::mem::zeroed();
    let saw_press = XCheckTypedWindowEvent(x, peer, KeyPress as i32, &mut unmodified) != 0
        && unmodified.xkey.keycode == code as u32;
    let saw_release = XCheckTypedWindowEvent(x, peer, KeyRelease as i32, &mut unmodified) != 0
        && unmodified.xkey.keycode == code as u32;
    pump(30);
    check(
        saw_press && saw_release && PRESSES[1] == 0 && RELEASES[1] == 0,
        "the unregistered press and release reach the focused X client",
    );
    check(
        XkbLockModifiers(x, XkbUseCoreKbd, LockMask | num, LockMask | num) != 0,
        "enable Caps and Num Lock on the private display",
    );
    let mut state: _XkbStateRec = std::mem::zeroed();
    check(
        XkbGetState(x, XkbUseCoreKbd, &mut state) == Success as i32
            && (state.locked_mods as u32 & (LockMask | num)) == (LockMask | num),
        "verify both keyboard locks are active",
    );
    let (mut delay, mut interval) = (0, 0);
    check(
        XkbGetAutoRepeatRate(x, XkbUseCoreKbd, &mut delay, &mut interval) != 0,
        "read XKB repeat timing",
    );
    press_chord(
        x,
        XK_Control_L as _,
        XK_Shift_L as _,
        XK_F10 as _,
        delay + 3 * interval,
    );
    check(
        PRESSES[1] == 1 && RELEASES[1] == 0,
        "one press and no early release while the key repeats with Caps and Num Lock",
    );
    fake_key(x, XK_Shift_L as _, false);
    fake_key(x, XK_Control_L as _, false);
    XSync(x, 0);
    pump(30);
    check(
        RELEASES[1] == 0,
        "releasing the modifiers does not release the hotkey",
    );
    fake_key(x, XK_F10 as _, false);
    XSync(x, 0);
    pump(30);
    check(
        RELEASES[1] == 1,
        "releasing the main key delivers one release after modifier changes",
    );
    chord(x, XK_Control_L as _, XK_Shift_L as _, XK_F10 as _, 30);
    chord(x, XK_Alt_L as _, XK_Super_L as _, XK_J as _, 30);
    check(
        PRESSES[1] == 2 && RELEASES[1] == 2 && PRESSES[2] == 1 && RELEASES[2] == 1,
        "fresh press and release pairs work for Ctrl/Shift and Alt/Super",
    );
    check(
        sp_hotkey(1, 0, null()) != 0 && sp_hotkey(1, 0, null()) == 0,
        "report whether a hotkey was released",
    );
    check(
        reserve(competitor, code, base | LockMask | num) == 0,
        "unregister releases its native grabs immediately",
    );
    release(x, code, base | LockMask | num);
    chord(x, XK_Control_L as _, XK_Shift_L as _, XK_F10 as _, 30);
    check(
        PRESSES[1] == 2 && RELEASES[1] == 2,
        "no event after unregister",
    );
    check(
        sp_hotkey(2, 0, null()) != 0,
        "release the second shortcut before testing callback cleanup",
    );
    if supported != 0 {
        check(
            XkbSetDetectableAutoRepeat(adapter, 0, null_mut()) == 0,
            "exercise legacy repeat on the fixture connection",
        );
    }
    check(
        sp_hotkey(3, 6, b"F10\0".as_ptr().cast()) != 0,
        "re-register previously released combo",
    );
    UNREGISTER_DURING = SP_HOTKEY;
    chord(x, XK_Control_L as _, XK_Shift_L as _, XK_F10 as _, 30);
    check(
        PRESSES[3] == 1
            && RELEASES[3] == 0
            && reserve(competitor, code, base | LockMask | num) == 0,
        "unregister in a press callback releases the native grab and suppresses key-up",
    );
    release(x, code, base | LockMask | num);
    check(
        sp_hotkey(3, 6, b"F10\0".as_ptr().cast()) != 0,
        "attach a new filter after callback cleanup",
    );
    UNREGISTER_DURING = SP_HOTKEY_RELEASED;
    press_chord(
        x,
        XK_Control_L as _,
        XK_Shift_L as _,
        XK_F10 as _,
        delay + 3 * interval,
    );
    check(
        PRESSES[3] == 2 && RELEASES[3] == 0,
        "legacy repeat does not deliver synthetic release or repeat presses",
    );
    release_chord(x, XK_Control_L as _, XK_Shift_L as _, XK_F10 as _);
    check(
        RELEASES[3] == 1 && reserve(competitor, code, base | LockMask | num) == 0,
        "unregister in a release callback releases the final native grab",
    );
    release(x, code, base | LockMask | num);
    if supported != 0 && initial != 0 {
        check(
            XkbSetDetectableAutoRepeat(adapter, 1, null_mut()) != 0,
            "restore the fixture connection's detectable repeat",
        );
    }
    check(
        sp_hotkey(3, 6, b"F10\0".as_ptr().cast()) != 0,
        "register the shortcut before shutdown",
    );
    UNREGISTER_DURING = 0;
    press_chord(x, XK_Control_L as _, XK_Shift_L as _, XK_F10 as _, 30);
    check(
        PRESSES[3] == 3 && RELEASES[3] == 1,
        "hold the shortcut before native quit",
    );
    sp_quit();
    fake_key(x, XK_F10 as _, false);
    fake_key(x, XK_Shift_L as _, false);
    fake_key(x, XK_Control_L as _, false);
    XSync(x, 0);
    sp_run();
    check(
        RELEASES[3] == 1 && reserve(competitor, code, base | LockMask | num) == 0,
        "native quit removes shortcuts without emitting their pending key-up",
    );
    gdk_display_close(competitor);
    println!("PASS: {mode} X11 global shortcut press/release, collision rollback, locks, repeat and cleanup.");
    0
}
