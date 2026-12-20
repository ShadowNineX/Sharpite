#include "../../include/sharpite.hpp"
#include <X11/XKBlib.h>
#include <X11/extensions/XTest.h>
#include <X11/keysym.h>
#include <gdk/gdkx.h>
#include <stdlib.h>

static int presses[4];
static int releases[4];
static int unregister_during;

static void check(gboolean ok, const char *description) {
  if (ok) return;
  g_printerr("FAIL: %s\n", description);
  exit(EXIT_FAILURE);
}

static int event(int id, int kind, const char *value, const char *source) {
  if (kind == SP_HOTKEY || kind == SP_HOTKEY_RELEASED) {
    check(id == 0 && value && !source, "native shortcut event payload");
    int index = atoi(value);
    check(index > 0 && index < (int)G_N_ELEMENTS(presses), "native shortcut registration ID");
    if (kind == SP_HOTKEY) ++presses[index];
    else {
      ++releases[index];
      check(releases[index] <= presses[index], "the release follows a delivered press");
    }
    if (unregister_during == kind && index == 3)
      check(sp_hotkey(index, 0, NULL), "unregister the final shortcut from its callback");
  }
  return 0;
}

static void asset(int id, const char *url, const char *method, const char *range,
                  const char *origin, void *ctx, sp_asset_reply_fn reply) {
  (void)id; (void)url; (void)method; (void)range; (void)origin; (void)ctx; (void)reply;
}

static int upload(int id, const char *url, void *ctx, sp_read_body_fn read) {
  (void)id; (void)url; (void)ctx; (void)read;
  return 0;
}

static void pump(unsigned int milliseconds) {
  gint64 deadline = g_get_monotonic_time() + (gint64)milliseconds * 1000;
  do {
    while (g_main_context_iteration(NULL, FALSE)) {}
    g_usleep(2000);
  } while (g_get_monotonic_time() < deadline);
}

static int reserve(GdkDisplay *display, KeyCode code, unsigned int modifiers) {
  Display *x = gdk_x11_display_get_xdisplay(display);
  gdk_x11_display_error_trap_push(display);
  XGrabKey(x, code, modifiers, DefaultRootWindow(x), False, GrabModeAsync, GrabModeAsync);
  return gdk_x11_display_error_trap_pop(display);
}

static void release(Display *x, KeyCode code, unsigned int modifiers) {
  XUngrabKey(x, code, modifiers, DefaultRootWindow(x));
  XSync(x, False);
}

static void fake_key(Display *x, KeySym symbol, gboolean down) {
  KeyCode code = XKeysymToKeycode(x, symbol);
  check(code && XTestFakeKeyEvent(x, code, down, 0), "dispatch the fixture's exact key");
}

static void press_chord(Display *x, KeySym first, KeySym second, KeySym key, unsigned int hold) {
  fake_key(x, first, TRUE);
  fake_key(x, second, TRUE);
  fake_key(x, key, TRUE);
  XSync(x, False);
  pump(hold);
}

static void release_chord(Display *x, KeySym first, KeySym second, KeySym key) {
  fake_key(x, key, FALSE);
  fake_key(x, second, FALSE);
  fake_key(x, first, FALSE);
  XSync(x, False);
  pump(30);
}

static void chord(Display *x, KeySym first, KeySym second, KeySym key, unsigned int hold) {
  press_chord(x, first, second, key, hold);
  release_chord(x, first, second, key);
}

int main(int argc, char **argv) {
  const char *private_display = g_getenv("SHARPITE_HOTKEY_TEST_DISPLAY");
  check(private_display && *private_display && g_strcmp0(private_display, g_getenv("DISPLAY")) == 0,
        "run only on the private Xvfb display created by the test script");
  const char *mode = argc > 1 ? argv[1] : "system";
  if (!g_strcmp0(mode, "chromium-container")) check(sp_chromium_mode(), "select Chromium GTK container");
  check(sp_init(event, asset, upload), "initialize the native GTK adapter");
  GdkDisplay *active = gdk_display_get_default();
  check(GDK_IS_X11_DISPLAY(active), "check GTK selected X11");
  if (!g_strcmp0(mode, "wayland-session")) {
    check(!sp_hotkey(1, 2 | 4, "F10"), "an X11 fallback in a Wayland session cannot register");
    g_print("PASS: Wayland session rejected the X11 fallback shortcut.\n");
    return 0;
  }
  check(!sp_use_hotkey_portal("org.sharpite.HotkeyProbe"), "native X11 continues to use passive grabs");

  GdkDisplay *competitor = gdk_display_open(private_display);
  check(competitor && competitor != active && active == gdk_display_get_default(),
        "open a second X client without replacing Sharpite's GTK display");
  Display *x = gdk_x11_display_get_xdisplay(competitor);
  int event_base, error_base, major, minor;
  check(XTestQueryExtension(x, &event_base, &error_base, &major, &minor), "require XTEST on the private display");
  Window root = DefaultRootWindow(x);
  Window peer = XCreateSimpleWindow(x, root, 0, 0, 160, 90, 0, 0, 0);
  XSelectInput(x, peer, KeyPressMask | KeyReleaseMask);
  XMapWindow(x, peer);
  XSetInputFocus(x, peer, RevertToParent, CurrentTime);
  XSync(x, False);
  pump(30);

  KeyCode code = XKeysymToKeycode(x, XK_F10);
  unsigned int base = ControlMask | ShiftMask;
  unsigned int num = XkbKeysymToModifiers(x, XK_Num_Lock);
  check(code && num && reserve(competitor, code, base | LockMask) == 0, "reserve one lock variant in another client");
  check(!sp_hotkey(1, 2 | 4, "F10"), "registration fails when only the Caps Lock variant collides");
  check(reserve(competitor, code, base) == 0 && reserve(competitor, code, base | num) == 0 &&
        reserve(competitor, code, base | LockMask | num) == 0, "collision rolls back the other lock variants");
  release(x, code, base);
  release(x, code, base | LockMask);
  release(x, code, base | num);
  release(x, code, base | LockMask | num);

  Display *adapter = gdk_x11_display_get_xdisplay(active);
  Bool detectable_supported = False;
  Bool initial_repeat = XkbGetDetectableAutoRepeat(adapter, &detectable_supported);
  if (detectable_supported)
    check(XkbSetDetectableAutoRepeat(adapter, True, NULL), "enable detectable repeat on the fixture connection");
  check(sp_hotkey(1, 2 | 4, "F10") && sp_hotkey(2, 1 | 8, "J"), "register Ctrl+Shift+F10 and Alt+Super+J");
  check(!sp_hotkey(1, 2, "F11") && !sp_hotkey(3, 2 | 4, "F10") && !sp_hotkey(3, 0, "J"),
        "reject duplicate IDs, duplicate chords and bare letters");
  check(reserve(competitor, code, base | LockMask | num) == BadAccess, "one client owns the registered lock variants");
  fake_key(x, XK_F10, TRUE);
  fake_key(x, XK_F10, FALSE);
  XSync(x, False);
  XEvent unmodified;
  gboolean saw_press = XCheckTypedWindowEvent(x, peer, KeyPress, &unmodified) && unmodified.xkey.keycode == code;
  gboolean saw_release = XCheckTypedWindowEvent(x, peer, KeyRelease, &unmodified) && unmodified.xkey.keycode == code;
  pump(30);
  check(saw_press && saw_release && !presses[1] && !releases[1],
        "the unregistered press and release reach the focused X client");

  check(XkbLockModifiers(x, XkbUseCoreKbd, LockMask | num, LockMask | num), "enable Caps and Num Lock on the private display");
  XkbStateRec state;
  check(XkbGetState(x, XkbUseCoreKbd, &state) == Success &&
        (state.locked_mods & (LockMask | num)) == (LockMask | num), "verify both keyboard locks are active");
  unsigned int repeat_delay, repeat_interval;
  check(XkbGetAutoRepeatRate(x, XkbUseCoreKbd, &repeat_delay, &repeat_interval), "read XKB repeat timing");
  press_chord(x, XK_Control_L, XK_Shift_L, XK_F10, repeat_delay + 3 * repeat_interval);
  check(presses[1] == 1 && !releases[1], "one press and no early release while the key repeats with Caps and Num Lock");
  fake_key(x, XK_Shift_L, FALSE);
  fake_key(x, XK_Control_L, FALSE);
  XSync(x, False);
  pump(30);
  check(!releases[1], "releasing the modifiers does not release the hotkey");
  fake_key(x, XK_F10, FALSE);
  XSync(x, False);
  pump(30);
  check(releases[1] == 1, "releasing the main key delivers one release after modifier changes");
  chord(x, XK_Control_L, XK_Shift_L, XK_F10, 30);
  chord(x, XK_Alt_L, XK_Super_L, XK_J, 30);
  check(presses[1] == 2 && releases[1] == 2 && presses[2] == 1 && releases[2] == 1,
        "fresh press and release pairs work for Ctrl/Shift and Alt/Super");

  check(sp_hotkey(1, 0, NULL) && !sp_hotkey(1, 0, NULL), "report whether a hotkey was released");
  check(reserve(competitor, code, base | LockMask | num) == 0, "unregister releases its native grabs immediately");
  release(x, code, base | LockMask | num);
  chord(x, XK_Control_L, XK_Shift_L, XK_F10, 30);
  check(presses[1] == 2 && releases[1] == 2, "no event after unregister");
  check(sp_hotkey(2, 0, NULL), "release the second shortcut before testing callback cleanup");
  if (detectable_supported)
    check(!XkbSetDetectableAutoRepeat(adapter, False, NULL), "exercise legacy repeat on the fixture connection");
  check(sp_hotkey(3, 2 | 4, "F10"), "re-register previously released combo");
  unregister_during = SP_HOTKEY;
  chord(x, XK_Control_L, XK_Shift_L, XK_F10, 30);
  check(presses[3] == 1 && !releases[3] && reserve(competitor, code, base | LockMask | num) == 0,
        "unregister in a press callback releases the native grab and suppresses key-up");
  release(x, code, base | LockMask | num);
  check(sp_hotkey(3, 2 | 4, "F10"), "attach a new filter after callback cleanup");
  unregister_during = SP_HOTKEY_RELEASED;
  press_chord(x, XK_Control_L, XK_Shift_L, XK_F10, repeat_delay + 3 * repeat_interval);
  check(presses[3] == 2 && !releases[3], "legacy repeat does not deliver synthetic release or repeat presses");
  release_chord(x, XK_Control_L, XK_Shift_L, XK_F10);
  check(releases[3] == 1 && reserve(competitor, code, base | LockMask | num) == 0,
        "unregister in a release callback releases the final native grab");
  release(x, code, base | LockMask | num);
  if (detectable_supported && initial_repeat)
    check(XkbSetDetectableAutoRepeat(adapter, True, NULL), "restore the fixture connection's detectable repeat");

  check(sp_hotkey(3, 2 | 4, "F10"), "register the shortcut before shutdown");
  unregister_during = 0;
  press_chord(x, XK_Control_L, XK_Shift_L, XK_F10, 30);
  check(presses[3] == 3 && releases[3] == 1, "hold the shortcut before native quit");
  sp_quit();
  fake_key(x, XK_F10, FALSE);
  fake_key(x, XK_Shift_L, FALSE);
  fake_key(x, XK_Control_L, FALSE);
  XSync(x, False);
  sp_run();
  check(releases[3] == 1 && reserve(competitor, code, base | LockMask | num) == 0,
        "native quit removes shortcuts without emitting their pending key-up");
  gdk_display_close(competitor);
  g_print("PASS: %s X11 global shortcut press/release, collision rollback, locks, repeat and cleanup.\n", mode);
  return 0;
}
