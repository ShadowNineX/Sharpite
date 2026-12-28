use super::*;
use std::{cell::RefCell, collections::HashMap, ffi::CStr};

struct NativeRef<T>(*mut T);

impl<T> NativeRef<T> {
    unsafe fn owned(ptr: *mut T) -> Option<Self> {
        (!ptr.is_null()).then(|| Self(ptr))
    }

    unsafe fn borrowed(ptr: *mut T) -> Option<Self> {
        Self::owned(ptr).inspect(|reference| {
            g_object_ref(reference.0.cast());
        })
    }
}

impl<T> Drop for NativeRef<T> {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.0.cast()) };
    }
}

struct Applied {
    target: NativeRef<GdkWindow>,
    device: NativeRef<GdkDevice>,
    previous: Option<NativeRef<GdkCursor>>,
    cursor: NativeRef<GdkCursor>,
}

impl Drop for Applied {
    fn drop(&mut self) {
        unsafe {
            let (target, device) = (self.target.0, self.device.0);
            if gdk_window_is_destroyed(target) == 0
                && gdk_window_get_device_cursor(target, device) == self.cursor.0
            {
                let previous = self.previous.as_ref().map_or(null_mut(), |cursor| cursor.0);
                gdk_window_set_device_cursor(target, device, previous);
            }
        }
    }
}

#[derive(Default)]
struct Appearance {
    icon: Option<NativeRef<GdkCursor>>,
    hidden: Option<NativeRef<GdkCursor>>,
    applied: Vec<Applied>,
}

thread_local! {
    static APPEARANCE: RefCell<HashMap<i32, Appearance>> = RefCell::new(HashMap::new());
}

unsafe fn supported() -> bool {
    // On X11 bundled Chromium owns a separate process's native child window.
    CHROMIUM == 0 || sp_chromium_wayland() != 0
}

fn cursor_name(name: &CStr) -> bool {
    matches!(
        name.to_bytes(),
        b"default"
            | b"crosshair"
            | b"pointer"
            | b"move"
            | b"text"
            | b"wait"
            | b"help"
            | b"progress"
            | b"not-allowed"
            | b"context-menu"
            | b"cell"
            | b"vertical-text"
            | b"alias"
            | b"copy"
            | b"no-drop"
            | b"grab"
            | b"grabbing"
            | b"all-scroll"
            | b"zoom-in"
            | b"zoom-out"
            | b"e-resize"
            | b"n-resize"
            | b"ne-resize"
            | b"nw-resize"
            | b"s-resize"
            | b"se-resize"
            | b"sw-resize"
            | b"w-resize"
            | b"ew-resize"
            | b"ns-resize"
            | b"nesw-resize"
            | b"nwse-resize"
            | b"col-resize"
            | b"row-resize"
    )
}

unsafe fn targets(w: *mut SharpiteWindow) -> Vec<*mut GdkWindow> {
    let top = gtk_widget_get_window((*w).window);
    if top.is_null() || gdk_window_is_destroyed(top) != 0 {
        return Vec::new();
    }
    let mut owned = vec![top];
    let content = gtk_widget_get_window((*w).surface);
    if !content.is_null()
        && content != top
        && gdk_window_is_destroyed(content) == 0
        && gdk_window_get_toplevel(content) == top
    {
        owned.push(content);
    }
    owned
}

unsafe fn devices(display: *mut GdkDisplay) -> Vec<*mut GdkDevice> {
    let mut owned = Vec::new();
    let seats = gdk_display_list_seats(display);
    let mut seat = seats;
    while !seat.is_null() {
        let pointer = gdk_seat_get_pointer((*seat).data.cast());
        if !pointer.is_null() {
            owned.push(pointer);
        }
        seat = (*seat).next;
    }
    g_list_free(seats);
    owned
}

unsafe fn refresh(w: *mut SharpiteWindow) {
    let id = (*w).id;
    APPEARANCE.with_borrow_mut(|all| {
        let Some(state) = all.get_mut(&id) else {
            return;
        };
        let Some(selected) = state.hidden.as_ref().or(state.icon.as_ref()) else {
            all.remove(&id);
            return;
        };
        let owned = targets(w);
        let devices = devices(gtk_widget_get_display((*w).window));
        state
            .applied
            .retain(|entry| owned.contains(&entry.target.0) && devices.contains(&entry.device.0));
        for target in owned {
            for &device in &devices {
                // WebKit can keep updating the default cursor. GDK prioritizes the
                // device override on the exact child without modifying that default.
                let current = gdk_window_get_device_cursor(target, device);
                if let Some(entry) = state
                    .applied
                    .iter_mut()
                    .find(|entry| entry.target.0 == target && entry.device.0 == device)
                {
                    if current != entry.cursor.0 {
                        entry.previous = NativeRef::borrowed(current);
                    }
                    if current != selected.0 {
                        gdk_window_set_device_cursor(target, device, selected.0);
                        entry.cursor = NativeRef::borrowed(selected.0).expect("live cursor");
                    }
                } else {
                    let previous = NativeRef::borrowed(current);
                    gdk_window_set_device_cursor(target, device, selected.0);
                    state.applied.push(Applied {
                        target: NativeRef::borrowed(target).expect("live GTK window"),
                        device: NativeRef::borrowed(device).expect("live seat pointer"),
                        previous,
                        cursor: NativeRef::borrowed(selected.0).expect("live cursor"),
                    });
                }
            }
        }
    });
}

unsafe extern "C" fn realized(widget: *mut GtkWidget, data: gpointer) {
    let w = lookup(data as isize as i32);
    if !w.is_null() && (widget == (*w).window || widget == (*w).surface) {
        refresh(w);
    }
}

unsafe extern "C" fn unrealizing(widget: *mut GtkWidget, data: gpointer) {
    let target = gtk_widget_get_window(widget);
    APPEARANCE.with_borrow_mut(|all| {
        if let Some(state) = all.get_mut(&(data as isize as i32)) {
            state.applied.retain(|entry| entry.target.0 != target);
        }
    });
}

pub(super) unsafe fn attach(w: *mut SharpiteWindow) {
    if !supported() {
        return;
    }
    for widget in [(*w).window, (*w).surface] {
        for (signal, callback, flags) in [
            (
                c"realize",
                realized as unsafe extern "C" fn(_, _),
                G_CONNECT_AFTER,
            ),
            (c"unrealize", unrealizing as unsafe extern "C" fn(_, _), 0),
        ] {
            g_signal_connect_data(
                widget.cast(),
                signal.as_ptr(),
                Some(std::mem::transmute::<
                    unsafe extern "C" fn(*mut GtkWidget, gpointer),
                    unsafe extern "C" fn(),
                >(callback)),
                (*w).id as isize as gpointer,
                None,
                flags,
            );
        }
    }
}

unsafe extern "C" fn seats_changed(_: *mut GdkDisplay, _: *mut GdkSeat, _: gpointer) {
    let ids = APPEARANCE.with_borrow(|all| all.keys().copied().collect::<Vec<_>>());
    for id in ids {
        let w = lookup(id);
        if !w.is_null() {
            refresh(w);
        }
    }
}

pub(super) unsafe fn observe_seats() {
    if !supported() {
        return;
    }
    let display = gdk_display_get_default();
    // A native run can quit and initialize again on the same display.
    if !g_object_get_data(display.cast(), c"sharpite-cursor-seats".as_ptr()).is_null() {
        return;
    }
    g_object_set_data(
        display.cast(),
        c"sharpite-cursor-seats".as_ptr(),
        1usize as gpointer,
    );
    for signal in [c"seat-added", c"seat-removed"] {
        g_signal_connect_data(
            display.cast(),
            signal.as_ptr(),
            Some(std::mem::transmute::<
                unsafe extern "C" fn(*mut GdkDisplay, *mut GdkSeat, gpointer),
                unsafe extern "C" fn(),
            >(seats_changed)),
            null_mut(),
            None,
            0,
        );
    }
}

pub(super) unsafe fn destroyed(id: i32) {
    APPEARANCE.with_borrow_mut(|all| all.remove(&id));
}

/// Sets a theme cursor or clears the override with a null name.
#[no_mangle]
pub unsafe extern "C" fn sp_window_set_cursor_icon(id: i32, name: *const c_char) -> i32 {
    let w = lookup(id);
    if QUITTING != 0 || w.is_null() || !supported() {
        return 0;
    }
    let icon = if name.is_null() {
        None
    } else {
        if !cursor_name(CStr::from_ptr(name)) {
            return 0;
        }
        let display = gtk_widget_get_display((*w).window);
        let Some(icon) = NativeRef::owned(gdk_cursor_new_from_name(display, name)) else {
            return 0;
        };
        Some(icon)
    };
    APPEARANCE.with_borrow_mut(|all| all.entry(id).or_default().icon = icon);
    refresh(w);
    1
}

/// Hides the cursor over this window until visibility is restored.
#[no_mangle]
pub unsafe extern "C" fn sp_window_set_cursor_visible(id: i32, visible: i32) -> i32 {
    let w = lookup(id);
    if QUITTING != 0 || w.is_null() || !supported() || !matches!(visible, 0 | 1) {
        return 0;
    }
    let hidden = if visible == 1 {
        None
    } else {
        let display = gtk_widget_get_display((*w).window);
        let Some(hidden) = NativeRef::owned(gdk_cursor_new_for_display(display, GDK_BLANK_CURSOR))
        else {
            return 0;
        };
        Some(hidden)
    };
    APPEARANCE.with_borrow_mut(|all| all.entry(id).or_default().hidden = hidden);
    refresh(w);
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cursor_names_use_canonical_theme_identifiers() {
        assert!(cursor_name(c"pointer"));
        assert!(cursor_name(c"not-allowed"));
        assert!(cursor_name(c"nesw-resize"));
        assert!(!cursor_name(c"notAllowed"));
        assert!(!cursor_name(c"none"));
        assert!(!cursor_name(c"https://example.invalid/cursor.png"));
    }

    #[test]
    #[ignore = "requires an isolated X11 or Wayland display with a pointer seat"]
    fn cursor_appearance_restores_defaults_and_previous_device_overrides() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        unsafe {
            assert_ne!(gtk_init_check(null_mut(), null_mut()), 0);
            let top = gtk_window_new(GTK_WINDOW_TOPLEVEL);
            let content = gtk_event_box_new();
            let peer_widget = gtk_window_new(GTK_WINDOW_TOPLEVEL);
            gtk_container_add(top.cast(), content);
            gtk_widget_show_all(top);
            gtk_widget_show_all(peer_widget);
            let mut window: SharpiteWindow = std::mem::zeroed();
            window.id = 1;
            window.window = top;
            window.surface = content;
            assert!(WINDOWS.is_null());
            WINDOWS = g_hash_table_new(None, None);
            g_hash_table_insert(
                WINDOWS,
                1usize as gpointer,
                (&mut window as *mut SharpiteWindow).cast(),
            );
            attach(&mut window);
            observe_seats();
            let targets = targets(&mut window);
            assert_eq!(targets.len(), 2);
            let display = gtk_widget_get_display(top);
            let pointers = devices(display);
            let pointer = *pointers
                .first()
                .expect("private display has a pointer seat");
            let content = targets[1];
            let text = NativeRef::owned(gdk_cursor_new_from_name(display, c"text".as_ptr()))
                .expect("text cursor");
            let peer = gtk_widget_get_window(peer_widget);
            gdk_window_set_device_cursor(content, pointer, text.0);
            let peer_cursor = gdk_window_get_device_cursor(peer, pointer);

            assert_eq!(sp_window_set_cursor_icon(0, c"crosshair".as_ptr()), 0);
            assert_eq!(
                sp_window_set_cursor_icon(1, c"not-a-css-cursor".as_ptr()),
                0
            );
            assert_eq!(sp_window_set_cursor_visible(1, -1), 0);
            assert_eq!(sp_window_set_cursor_icon(1, c"crosshair".as_ptr()), 1);
            let themed = gdk_window_get_device_cursor(content, pointer);
            assert!(!themed.is_null());
            assert_ne!(themed, text.0);
            assert_eq!(gdk_window_get_device_cursor(targets[0], pointer), themed);
            assert_eq!(gdk_window_get_device_cursor(peer, pointer), peer_cursor);
            assert_eq!(sp_window_set_cursor_visible(1, 0), 1);
            let hidden = gdk_window_get_device_cursor(content, pointer);
            assert!(!hidden.is_null());
            assert_ne!(hidden, themed);
            assert_eq!(gdk_window_get_device_cursor(targets[0], pointer), hidden);
            assert_eq!(gdk_window_get_device_cursor(peer, pointer), peer_cursor);

            let hand = NativeRef::owned(gdk_cursor_new_from_name(display, c"pointer".as_ptr()))
                .expect("hand cursor");
            gdk_window_set_cursor(content, hand.0);
            assert_eq!(gdk_window_get_cursor(content), hand.0);
            assert_eq!(gdk_window_get_device_cursor(content, pointer), hidden);
            assert_eq!(sp_window_set_cursor_visible(1, 1), 1);
            assert_eq!(gdk_window_get_device_cursor(content, pointer), themed);
            assert_eq!(sp_window_set_cursor_icon(1, null_mut()), 1);
            assert_eq!(gdk_window_get_device_cursor(content, pointer), text.0);
            assert_eq!(
                gdk_window_get_device_cursor(targets[0], pointer),
                null_mut()
            );
            assert_eq!(gdk_window_get_cursor(content), hand.0);

            assert_eq!(sp_window_set_cursor_icon(1, c"crosshair".as_ptr()), 1);
            let outside = NativeRef::owned(gdk_cursor_new_from_name(display, c"wait".as_ptr()))
                .expect("wait cursor");
            gdk_window_set_device_cursor(content, pointer, outside.0);
            destroyed(1);
            assert_eq!(gdk_window_get_device_cursor(content, pointer), outside.0);
            assert_eq!(
                gdk_window_get_device_cursor(targets[0], pointer),
                null_mut()
            );
            g_hash_table_remove(WINDOWS, 1usize as gpointer);
            gtk_widget_destroy(top);
            gtk_widget_destroy(peer_widget);
            g_hash_table_unref(WINDOWS);
            WINDOWS = null_mut();
            println!("PASS: GTK per-window cursor shape and hiding preserve browser defaults and previous native overrides");
        }
    }
}
