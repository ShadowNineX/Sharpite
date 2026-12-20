#ifdef GDK_WINDOWING_X11
#include <X11/XKBlib.h>
#include <X11/keysym.h>

typedef struct {
  int index;
  KeyCode code;
  unsigned int modifiers, locks;
  gboolean pressed;
  Time pressed_at;
} SharpiteHotkey;

static GdkWindow *hotkey_root;
static GList *hotkeys;
static gboolean hotkey_detectable_repeat;

static void emit_hotkey(int kind, int registration) {
  char index[16];
  g_snprintf(index, sizeof index, "%d", registration);
  emit(0, kind, index, NULL);
}

static gboolean is_repeat_release(const XKeyEvent *key) {
  // Servers without detectable autorepeat send a release/press pair with the
  // same timestamp. Inspect that pair without taking the next event from GDK.
  if (!XEventsQueued(key->display, QueuedAfterReading)) return FALSE;
  XEvent next;
  XPeekEvent(key->display, &next);
  return next.type == KeyPress && !next.xkey.send_event && next.xkey.window == key->window &&
         next.xkey.keycode == key->keycode && next.xkey.time == key->time;
}

static GdkFilterReturn hotkey_event(GdkXEvent *native, GdkEvent *event, gpointer unused) {
  (void)event;
  (void)unused;
  const XEvent *x = native;
  if (quitting || (x->type != KeyPress && x->type != KeyRelease) || x->xkey.send_event)
    return GDK_FILTER_CONTINUE;

  const XKeyEvent *key = &x->xkey;
  unsigned int state = key->state & (ShiftMask | LockMask | ControlMask |
                                     Mod1Mask | Mod2Mask | Mod3Mask | Mod4Mask | Mod5Mask);
  SharpiteHotkey *match = NULL;
  for (GList *p = hotkeys; p; p = p->next) {
    SharpiteHotkey *hotkey = p->data;
    if (hotkey->code != key->keycode) continue;
    if (hotkey->pressed) {
      if (x->type == KeyRelease && (hotkey_detectable_repeat || !is_repeat_release(key))) {
        hotkey->pressed = FALSE;
        emit_hotkey(SP_HOTKEY_RELEASED, hotkey->index);
      }
      return GDK_FILTER_REMOVE;
    }
    if ((state & ~hotkey->locks) == hotkey->modifiers) match = hotkey;
  }
  if (x->type != KeyPress || !match) return GDK_FILTER_CONTINUE;

  match->pressed = TRUE;
  match->pressed_at = key->time;
  emit_hotkey(SP_HOTKEY, match->index);
  return GDK_FILTER_REMOVE;
}

static gboolean add_hotkey_modifier(unsigned int *mask, unsigned int modifier) {
  // A logical modifier must resolve to one distinct real modifier.
  if (!modifier || (modifier & (modifier - 1)) ||
      !(modifier & (Mod1Mask | Mod2Mask | Mod3Mask | Mod4Mask | Mod5Mask)) || (*mask & modifier))
    return FALSE;
  *mask |= modifier;
  return TRUE;
}

static void set_hotkey_grabs(GdkWindow *root, const SharpiteHotkey *hotkey, gboolean grab) {
  GdkDisplay *display = gdk_window_get_display(root);
  Display *xdisplay = gdk_x11_display_get_xdisplay(display);
  Window xroot = gdk_x11_window_get_xid(root);
  unsigned int locks = hotkey->locks;
  unsigned int subset = locks;
  for (;;) {
    unsigned int mask = hotkey->modifiers | subset;
    if (grab)
      XGrabKey(xdisplay, hotkey->code, mask, xroot, False, GrabModeAsync, GrabModeAsync);
    else
      XUngrabKey(xdisplay, hotkey->code, mask, xroot);
    if (!subset) break;
    subset = (subset - 1) & locks;
  }
  // UngrabKey removes a passive grab. End any still-active grab from this
  // press as well, without touching a later grab by GTK or another shortcut.
  if (!grab && hotkey->pressed) XUngrabKeyboard(xdisplay, hotkey->pressed_at);
}

static void remove_hotkey(GList *entry) {
  GdkDisplay *display = gdk_window_get_display(hotkey_root);
  set_hotkey_grabs(hotkey_root, entry->data, FALSE);
  gdk_display_sync(display);
  g_free(entry->data);
  hotkeys = g_list_delete_link(hotkeys, entry);
  if (!hotkeys) {
    gdk_window_remove_filter(hotkey_root, hotkey_event, NULL);
    hotkey_root = NULL;
  }
}

static void clear_hotkeys(void) {
  while (hotkeys) remove_hotkey(hotkeys);
}

static gboolean is_xwayland(GdkDisplay *display) {
  int opcode, event, error;
  return g_strcmp0(g_getenv("XDG_SESSION_TYPE"), "wayland") == 0 ||
      XQueryExtension(gdk_x11_display_get_xdisplay(display), "XWAYLAND", &opcode, &event, &error);
}

static int set_hotkey(int index, int modifiers, const char *key) {
  if (index <= 0 || index > 0xbfff || (modifiers & ~15)) return 0;
  for (GList *p = hotkeys; p; p = p->next) {
    const SharpiteHotkey *hotkey = p->data;
    if (hotkey->index != index) continue;
    if (key) return 0;
    remove_hotkey(p);
    return 1;
  }
  if (!key || quitting) return 0;

  GdkDisplay *display = gdk_display_get_default();
  if (!display || !GDK_IS_X11_DISPLAY(display) || is_xwayland(display)) return 0;
  Display *xdisplay = gdk_x11_display_get_xdisplay(display);

  KeySym symbol = gdk_keyval_from_name(key);
  gboolean function = symbol >= XK_F1 && symbol <= XK_F24;
  if (!function && (!modifiers || !((symbol >= XK_A && symbol <= XK_Z) ||
                                    (symbol >= XK_0 && symbol <= XK_9))))
    return 0;
  SharpiteHotkey candidate = {.index = index, .code = XKeysymToKeycode(xdisplay, symbol)};
  if (!candidate.code) return 0;

  if (modifiers & 2) candidate.modifiers |= ControlMask;
  if (modifiers & 4) candidate.modifiers |= ShiftMask;
  if ((modifiers & 1) && !add_hotkey_modifier(&candidate.modifiers,
      XkbKeysymToModifiers(xdisplay, XK_Alt_L) | XkbKeysymToModifiers(xdisplay, XK_Alt_R)))
    return 0;
  if ((modifiers & 8) && !add_hotkey_modifier(&candidate.modifiers,
      XkbKeysymToModifiers(xdisplay, XK_Super_L) | XkbKeysymToModifiers(xdisplay, XK_Super_R)))
    return 0;

  candidate.locks = LockMask | ((XkbKeysymToModifiers(xdisplay, XK_Num_Lock) |
    XkbKeysymToModifiers(xdisplay, XK_Scroll_Lock)) & (Mod1Mask | Mod2Mask | Mod3Mask | Mod4Mask | Mod5Mask));
  if (candidate.modifiers & candidate.locks) return 0;
  for (GList *p = hotkeys; p; p = p->next) {
    const SharpiteHotkey *hotkey = p->data;
    if (hotkey->code == candidate.code &&
        !((hotkey->modifiers ^ candidate.modifiers) & ~(hotkey->locks | candidate.locks)))
      return 0;
  }

  GdkWindow *root = gdk_screen_get_root_window(gdk_display_get_default_screen(display));
  gdk_x11_display_error_trap_push(display);
  set_hotkey_grabs(root, &candidate, TRUE);
  if (gdk_x11_display_error_trap_pop(display)) {
    // Grabbing one lock variant can succeed before another reports a conflict.
    set_hotkey_grabs(root, &candidate, FALSE);
    gdk_display_sync(display);
    return 0;
  }
  if (!hotkeys) {
    hotkey_root = root;
    hotkey_detectable_repeat = XkbGetDetectableAutoRepeat(xdisplay, NULL);
    gdk_window_add_filter(hotkey_root, hotkey_event, NULL);
  }
  hotkeys = g_list_prepend(hotkeys, g_memdup2(&candidate, sizeof candidate));
  return 1;
}
#else
static void clear_hotkeys(void) {}
static int set_hotkey(int index, int modifiers, const char *key) {
  (void)index;
  (void)modifiers;
  (void)key;
  return 0;
}
#endif
