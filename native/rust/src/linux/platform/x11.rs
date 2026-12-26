//! Native X11 global shortcuts. Resolve modifier mappings at registration,
//! grab every lock combination, and filter server-generated events only.
use super::*;
use std::cell::RefCell;

const MODIFIERS: u32 = Mod1Mask | Mod2Mask | Mod3Mask | Mod4Mask | Mod5Mask;

#[derive(Clone, Copy)]
struct Shortcut {
    index: i32,
    code: u32,
    modifiers: u32,
    locks: u32,
    pressed: Option<Time>,
    root: *mut GdkWindow,
    detectable_repeat: bool,
}

thread_local! {
    static SHORTCUTS: RefCell<Vec<Shortcut>> = const { RefCell::new(Vec::new()) };
}

unsafe fn repeat_release(key: &XKeyEvent) -> bool {
    // Servers without detectable auto-repeat pair a release with a press at
    // the same timestamp. Leave the press on the queue for GDK.
    if XEventsQueued(key.display, QueuedAfterReading as i32) == 0 {
        return false;
    }
    let mut next = XEvent::default();
    XPeekEvent(key.display, &mut next);
    next.type_ == KeyPress as i32
        && next.xkey.send_event == 0
        && next.xkey.window == key.window
        && next.xkey.keycode == key.keycode
        && next.xkey.time == key.time
}

unsafe extern "C" fn filter(
    native: *mut GdkXEvent,
    _: *mut GdkEvent,
    _: gpointer,
) -> GdkFilterReturn {
    let x = &*native.cast::<XEvent>();
    let press = x.type_ == KeyPress as i32;
    if QUITTING != 0 || (!press && x.type_ != KeyRelease as i32) || x.xkey.send_event != 0 {
        return GDK_FILTER_CONTINUE;
    }
    let key = &x.xkey;
    let state = key.state & (ShiftMask | LockMask | ControlMask | MODIFIERS);
    let result = SHORTCUTS.with_borrow_mut(|shortcuts| {
        if let Some(h) = shortcuts
            .iter_mut()
            .find(|h| h.code == key.keycode && h.pressed.is_some())
        {
            if !press && (h.detectable_repeat || !repeat_release(key)) {
                h.pressed = None;
                return Some((SP_HOTKEY_RELEASED, h.index));
            }
            return Some((0, 0));
        }
        if !press {
            return None;
        }
        let h = shortcuts
            .iter_mut()
            .find(|h| h.code == key.keycode && state & !h.locks == h.modifiers)?;
        h.pressed = Some(key.time);
        Some((SP_HOTKEY, h.index))
    });
    let Some((kind, index)) = result else {
        return GDK_FILTER_CONTINUE;
    };
    // An event handler may remove its own registration.
    if kind != 0 {
        let text = CString::new(index.to_string()).unwrap();
        emit(0, kind, text.as_ptr(), null());
    }
    GDK_FILTER_REMOVE
}

impl Shortcut {
    unsafe fn grab(self, enable: bool) {
        let display = gdk_x11_display_get_xdisplay(gdk_window_get_display(self.root));
        let root = gdk_x11_window_get_xid(self.root);
        let mut subset = self.locks;
        loop {
            let mask = self.modifiers | subset;
            if enable {
                XGrabKey(
                    display,
                    self.code as i32,
                    mask,
                    root,
                    0,
                    GrabModeAsync as i32,
                    GrabModeAsync as i32,
                );
            } else {
                XUngrabKey(display, self.code as i32, mask, root);
            }
            if subset == 0 {
                break;
            }
            subset = (subset - 1) & self.locks;
        }
        if !enable {
            if let Some(time) = self.pressed {
                XUngrabKeyboard(display, time);
            }
            gdk_display_sync(gdk_window_get_display(self.root));
        }
    }
}

unsafe fn unregister(index: i32) -> bool {
    let result = SHORTCUTS.with_borrow_mut(|items| {
        let i = items.iter().position(|v| v.index == index)?;
        Some((items.swap_remove(i), items.is_empty()))
    });
    let Some((h, last)) = result else {
        return false;
    };
    if last {
        gdk_window_remove_filter(h.root, Some(filter), null_mut());
    }
    h.grab(false);
    true
}

pub(in crate::linux) unsafe fn clear_hotkeys() {
    while let Some(index) = SHORTCUTS.with_borrow(|items| items.last().map(|h| h.index)) {
        unregister(index);
    }
}

pub(in crate::linux) unsafe fn is_xwayland(display: *mut GdkDisplay) -> gboolean {
    let (mut opcode, mut event, mut error) = (0, 0, 0);
    (std::env::var_os("XDG_SESSION_TYPE").is_some_and(|s| s == "wayland")
        || XQueryExtension(
            gdk_x11_display_get_xdisplay(display),
            c"XWAYLAND".as_ptr(),
            &mut opcode,
            &mut event,
            &mut error,
        ) != 0) as i32
}

pub(in crate::linux) unsafe fn set_hotkey(index: i32, modifiers: i32, key: *const c_char) -> i32 {
    if !(1..=0xbfff).contains(&index) || modifiers & !15 != 0 {
        return 0;
    }
    if key.is_null() {
        return unregister(index) as i32;
    }
    let display = gdk_display_get_default();
    if QUITTING != 0
        || display.is_null()
        || g_type_check_instance_is_a(display.cast(), gdk_x11_display_get_type()) == 0
        || is_xwayland(display) != 0
    {
        return 0;
    }
    let dpy = gdk_x11_display_get_xdisplay(display);
    let symbol = gdk_keyval_from_name(key);
    if !(XK_F1..=XK_F24).contains(&symbol)
        && (modifiers == 0 || !((XK_A..=XK_Z).contains(&symbol) || (XK_0..=XK_9).contains(&symbol)))
    {
        return 0;
    }
    let code = XKeysymToKeycode(dpy, symbol.into()) as u32;
    if code == 0 {
        return 0;
    }
    let mut mask = 0;
    if modifiers & 2 != 0 {
        mask |= ControlMask
    }
    if modifiers & 4 != 0 {
        mask |= ShiftMask
    }
    let mapped =
        |a: u32, b: u32| XkbKeysymToModifiers(dpy, a.into()) | XkbKeysymToModifiers(dpy, b.into());
    for (flag, left, right) in [(1, XK_Alt_L, XK_Alt_R), (8, XK_Super_L, XK_Super_R)] {
        if modifiers & flag == 0 {
            continue;
        }
        let real = mapped(left, right);
        if !real.is_power_of_two() || real & MODIFIERS == 0 || real & mask != 0 {
            return 0;
        }
        mask |= real;
    }
    let locks = LockMask | (mapped(XK_Num_Lock, XK_Scroll_Lock) & MODIFIERS);
    if locks & mask != 0
        || SHORTCUTS.with_borrow(|items| {
            items.iter().any(|h| {
                h.index == index
                    || (h.code == code && (h.modifiers ^ mask) & !(h.locks | locks) == 0)
            })
        })
    {
        return 0;
    }
    let root = gdk_screen_get_root_window(gdk_display_get_default_screen(display));
    let candidate = Shortcut {
        index,
        code,
        modifiers: mask,
        locks,
        root,
        pressed: None,
        detectable_repeat: XkbGetDetectableAutoRepeat(dpy, null_mut()) != 0,
    };
    gdk_x11_display_error_trap_push(display);
    candidate.grab(true);
    if gdk_x11_display_error_trap_pop(display) != 0 {
        // A conflict can arrive after a subset of lock variants succeeded.
        candidate.grab(false);
        return 0;
    }
    if SHORTCUTS.with_borrow(|items| items.is_empty()) {
        gdk_window_add_filter(root, Some(filter), null_mut());
    }
    SHORTCUTS.with_borrow_mut(|items| items.push(candidate));
    1
}
