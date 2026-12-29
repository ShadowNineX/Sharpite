//! Opt-in dismissal of a GTK3 window without closing its host.
use super::*;
use std::{
    cell::{Cell, RefCell},
    collections::{hash_map::Entry, HashMap},
    ffi::CStr,
};

const FOCUS_LOST: i32 = 1;
const ESCAPE: i32 = 2;
const POLICY: &CStr = c"sharpite-transient-hide";

thread_local! {
    static INITIALIZED: Cell<bool> = const { Cell::new(false) };
    static PREPARED: RefCell<HashMap<i32, i32>> = RefCell::new(HashMap::new());
}

struct Policy {
    id: i32,
    flags: i32,
    was_active: Cell<bool>,
    idle: Cell<u32>,
    keys: *mut GtkEventController,
}

pub(super) fn initialize() {
    PREPARED.with_borrow_mut(HashMap::clear);
    INITIALIZED.set(true);
}

#[no_mangle]
pub unsafe extern "C" fn sp_linux_transient_hide_prepare(id: i32, flags: i32) -> i32 {
    if !INITIALIZED.get()
        || QUITTING != 0
        || id <= 0
        || !(1..=(FOCUS_LOST | ESCAPE)).contains(&flags)
        || !lookup(id).is_null()
    {
        return 0;
    }

    PREPARED.with_borrow_mut(|policies| match policies.entry(id) {
        Entry::Vacant(slot) => {
            slot.insert(flags);
            1
        }
        Entry::Occupied(_) => 0,
    })
}

#[no_mangle]
pub extern "C" fn sp_linux_transient_hide_cancel(id: i32) {
    PREPARED.with_borrow_mut(|policies| {
        policies.remove(&id);
    });
}

unsafe fn policy(widget: *mut GtkWidget) -> *const Policy {
    g_object_get_data(widget.cast(), POLICY.as_ptr()).cast()
}

unsafe extern "C" fn free_policy(data: gpointer) {
    let policy = Box::from_raw(data.cast::<Policy>());
    if !policy.keys.is_null() {
        g_object_unref(policy.keys.cast());
    }
}

unsafe fn cancel_idle(policy: &Policy) {
    let source = policy.idle.replace(0);
    if source != 0 {
        g_source_remove(source);
    }
}

unsafe extern "C" fn unmapped(widget: *mut GtkWidget, _: gpointer) {
    let policy = &*policy(widget);
    policy.was_active.set(false);
    cancel_idle(policy);
}

unsafe fn has_foreground_transient(owner: *mut GtkWindow) -> bool {
    let windows = gtk_window_list_toplevels();
    let mut node = windows;
    let mut result = false;
    while !node.is_null() {
        let candidate = (*node).data.cast::<GtkWindow>();
        if candidate != owner
            && gtk_widget_get_mapped(candidate.cast()) != 0
            && (gtk_window_is_active(candidate) != 0 || gtk_window_get_modal(candidate) != 0)
        {
            let mut transient = gtk_window_get_transient_for(candidate);
            for _ in 0..64 {
                if transient.is_null() || transient == candidate {
                    break;
                }
                if transient == owner {
                    result = true;
                    break;
                }
                transient = gtk_window_get_transient_for(transient);
            }
        }
        if result {
            break;
        }
        node = (*node).next;
    }
    g_list_free(windows);
    result
}

unsafe fn eligible(id: i32, widget: *mut GtkWidget) -> bool {
    if QUITTING != 0 {
        return false;
    }
    let window = lookup(id);
    if window.is_null()
        || (*window).window != widget
        || gtk_widget_get_mapped(widget) == 0
        || gtk_widget_is_sensitive(widget) == 0
    {
        return false;
    }
    let surface = gtk_widget_get_window(widget);
    let owner = widget.cast();
    !surface.is_null()
        && gdk_window_get_state(surface) & GDK_WINDOW_STATE_ICONIFIED == 0
        && gtk_window_group_get_current_grab(gtk_window_get_group(owner)).is_null()
        && !has_foreground_transient(owner)
}

unsafe extern "C" fn finish_focus_loss(data: gpointer) -> gboolean {
    let widget = data.cast::<GtkWidget>();
    let policy = &*policy(widget);
    policy.idle.set(0);
    if gtk_window_is_active(widget.cast()) == 0 && eligible(policy.id, widget) {
        window::sp_hide(policy.id);
    }
    0
}

unsafe extern "C" fn focus_changed(widget: *mut GtkWidget, _: *mut GParamSpec, _: gpointer) {
    let policy = &*policy(widget);
    let active = gtk_window_is_active(widget.cast()) != 0;
    let was_active = policy.was_active.replace(active);
    cancel_idle(policy);
    if was_active && !active {
        queue_focus_loss(widget, policy);
    }
}

unsafe fn queue_focus_loss(widget: *mut GtkWidget, policy: &Policy) {
    if policy.idle.get() != 0 || gtk_widget_get_mapped(widget) == 0 {
        return;
    }
    // Let GTK process the newly focused window or popup grab first.
    let source = g_idle_add_full(
        G_PRIORITY_DEFAULT_IDLE as i32,
        Some(finish_focus_loss),
        g_object_ref(widget.cast()).cast(),
        Some(g_object_unref),
    );
    policy.idle.set(source);
}

pub(super) unsafe fn owned_focus_changed(widget: *mut GtkWidget, event: *mut GdkEvent) {
    if event.is_null() || (*event).type_ != GDK_FOCUS_CHANGE || (*event).focus_change.in_ != 0 {
        return;
    }
    // The parent may have already lost its own focus to this window. Recheck
    // wanted ancestors when an owned window leaves focus, too.
    let mut parent = gtk_window_get_transient_for(widget.cast());
    for _ in 0..64 {
        if parent.is_null() || parent.cast::<GtkWidget>() == widget {
            break;
        }
        let parent_widget = parent.cast();
        if let Some(policy) = policy(parent_widget).as_ref() {
            if policy.flags & FOCUS_LOST != 0 {
                queue_focus_loss(parent_widget, policy);
            }
        }
        parent = gtk_window_get_transient_for(parent);
    }
}

unsafe extern "C" fn key_pressed(
    controller: *mut GtkEventControllerKey,
    keyval: u32,
    _: u32,
    state: GdkModifierType,
    _: gpointer,
) -> gboolean {
    if keyval != GDK_KEY_Escape || state & gtk_accelerator_get_default_mod_mask() != 0 {
        return 0;
    }
    let widget = gtk_event_controller_get_widget(controller.cast());
    if widget.is_null() || gtk_window_is_active(widget.cast()) == 0 {
        return 0;
    }
    let event = gtk_get_current_event();
    if event.is_null() {
        return 0;
    }
    let owned_press = (*event).type_ == GDK_KEY_PRESS && {
        let key = &(*event).key;
        key.send_event == 0
            && !key.window.is_null()
            && gdk_window_get_toplevel(key.window) == gtk_widget_get_window(widget)
    };
    gdk_event_free(event);
    if !owned_press {
        return 0;
    }
    let id = (*policy(widget)).id;
    if !eligible(id, widget) {
        return 0;
    }
    window::sp_hide(id);
    1
}

pub(super) unsafe fn attach(id: i32, widget: *mut GtkWidget) {
    let Some(flags) = PREPARED.with_borrow_mut(|policies| policies.remove(&id)) else {
        return;
    };
    let keys = if flags & ESCAPE != 0 {
        gtk_event_controller_key_new(widget)
    } else {
        null_mut()
    };
    let policy = Box::new(Policy {
        id,
        flags,
        was_active: Cell::new(false),
        idle: Cell::new(0),
        keys,
    });
    g_object_set_data_full(
        widget.cast(),
        POLICY.as_ptr(),
        Box::into_raw(policy).cast(),
        Some(free_policy),
    );
    if flags & FOCUS_LOST != 0 {
        for (signal, callback) in [
            (c"notify::is-active", focus_changed as *const ()),
            (c"unmap", unmapped as *const ()),
            (c"destroy", unmapped as *const ()),
        ] {
            g_signal_connect_data(
                widget.cast(),
                signal.as_ptr(),
                Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                    callback,
                )),
                null_mut(),
                None,
                0,
            );
        }
    }
    if !keys.is_null() {
        gtk_event_controller_set_propagation_phase(keys, GTK_PHASE_CAPTURE);
        g_signal_connect_data(
            keys.cast(),
            c"key-pressed".as_ptr(),
            Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                key_pressed as *const (),
            )),
            null_mut(),
            None,
            0,
        );
    }
}

#[cfg(all(test, feature = "linux-fixtures"))]
mod tests {
    use super::*;
    use std::{
        ptr::null,
        time::{Duration, Instant},
    };

    thread_local! {
        static CLOSES: Cell<u32> = const { Cell::new(0) };
    }
    const ESCAPE_WINDOW: i32 = 401;

    unsafe extern "C" fn event(_: i32, kind: i32, _: *const c_char, _: *const c_char) -> i32 {
        if matches!(kind, SP_CLOSING | SP_CLOSED) {
            CLOSES.set(CLOSES.get() + 1);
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

    unsafe extern "C" fn upload(
        _: i32,
        _: *const c_char,
        _: *mut c_void,
        _: sp_read_body_fn,
    ) -> i32 {
        0
    }

    unsafe fn wait_for(stage: &str, ready: impl Fn() -> bool) {
        let deadline = Instant::now() + Duration::from_secs(5);
        while !ready() {
            assert!(
                Instant::now() < deadline,
                "GTK dismissal fixture did not reach {stage}"
            );
            while g_main_context_iteration(null_mut(), 0) != 0 {}
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    unsafe fn create(id: i32, name: &CStr) -> *mut GtkWidget {
        assert_eq!(
            window::sp_create_window(
                id,
                name.as_ptr(),
                300,
                220,
                c"about:blank".as_ptr(),
                c"".as_ptr(),
                0,
                0,
                null(),
                0,
            ),
            1
        );
        assert!(
            !(*lookup(id)).view.is_null(),
            "fixture must use the system WebKitGTK view"
        );
        (*lookup(id)).window
    }

    unsafe fn press(x11: *mut Display, modifiers: &[KeySym], key: KeySym) {
        for (&key, down) in modifiers
            .iter()
            .map(|key| (key, 1))
            .chain([(&key, 1), (&key, 0)])
            .chain(modifiers.iter().rev().map(|key| (key, 0)))
        {
            let code = XKeysymToKeycode(x11, key);
            assert_ne!(code, 0);
            assert_ne!(XTestFakeKeyEvent(x11, code.into(), down, 0), 0);
        }
        XSync(x11, 0);
    }

    unsafe fn settle() {
        let until = Instant::now() + Duration::from_millis(120);
        wait_for("the next input dispatch", || Instant::now() >= until);
    }

    unsafe fn init() -> *mut Display {
        let display = std::env::var("DISPLAY").expect("private X11 server for native test input");
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        assert_eq!(
            std::env::var("SHARPITE_HOTKEY_TEST_DISPLAY").as_deref(),
            Ok(display.as_str())
        );
        let x11 = XOpenDisplay(null());
        assert!(!x11.is_null());
        assert_eq!(sp_linux_transient_hide_prepare(ESCAPE_WINDOW, ESCAPE), 0);
        assert_eq!(window::sp_init(Some(event), Some(asset), Some(upload)), 1);
        x11
    }

    unsafe fn verify_escape(x11: *mut Display, backend: &CStr) -> *mut GtkWidget {
        assert_eq!(sp_linux_transient_hide_prepare(0, ESCAPE), 0);
        assert_eq!(sp_linux_transient_hide_prepare(ESCAPE_WINDOW, 4), 0);
        assert_eq!(sp_linux_transient_hide_prepare(ESCAPE_WINDOW, ESCAPE), 1);
        assert_eq!(
            sp_linux_transient_hide_prepare(ESCAPE_WINDOW, FOCUS_LOST),
            0
        );
        let escape = create(ESCAPE_WINDOW, c"Hide on Escape");
        let display = gtk_widget_get_display(escape);
        assert_eq!(
            CStr::from_ptr(g_type_name_from_instance(display.cast())),
            backend
        );
        assert_eq!(sp_linux_transient_hide_prepare(ESCAPE_WINDOW, ESCAPE), 0);
        gtk_window_present(escape.cast());
        wait_for("the Escape-enabled window becoming active", || {
            gtk_window_is_active(escape.cast()) != 0
        });
        press(x11, &[XK_Shift_L.into()], XK_Escape.into());
        settle();
        assert_ne!(gtk_widget_get_mapped(escape), 0);
        press(x11, &[], XK_Escape.into());
        wait_for("Escape hiding the configured window", || {
            gtk_widget_get_mapped(escape) == 0
        });
        assert_eq!(CLOSES.get(), 0);
        assert_eq!((*lookup(ESCAPE_WINDOW)).window, escape);
        window::sp_show(ESCAPE_WINDOW);
        wait_for("reshowing the hidden host", || {
            gtk_widget_get_mapped(escape) != 0
        });
        escape
    }

    #[test]
    #[ignore = "requires native Wayland Weston with its keyboard fed by a private Xvfb server"]
    fn gtk3_wayland_transient_escape_preserves_window() {
        unsafe {
            let x11 = init();
            verify_escape(x11, c"GdkWaylandDisplay");
            window::sp_close(ESCAPE_WINDOW);
            wait_for("the Wayland window closing normally", || {
                lookup(ESCAPE_WINDOW).is_null()
            });
            XCloseDisplay(x11);
            println!("PASS: native Wayland GTK3 WebKitGTK Escape hides and reshows the window");
        }
    }

    #[test]
    #[ignore = "requires native Wayland Weston kiosk shell nested inside private Xvfb"]
    fn gtk3_wayland_transient_hides_on_compositor_focus_loss() {
        unsafe {
            const FOCUS: i32 = 402;
            let x11 = init();
            assert_eq!(sp_linux_transient_hide_prepare(FOCUS, FOCUS_LOST), 1);
            let focus = create(FOCUS, c"Wayland focus policy");
            let display = gtk_widget_get_display(focus);
            assert_eq!(
                CStr::from_ptr(g_type_name_from_instance(display.cast())),
                c"GdkWaylandDisplay"
            );
            gtk_window_present(focus.cast());
            wait_for("the Wayland window becoming active", || {
                gtk_window_is_active(focus.cast()) != 0
            });

            let modal = gtk_window_new(GTK_WINDOW_TOPLEVEL);
            gtk_window_set_transient_for(modal.cast(), focus.cast());
            gtk_window_set_modal(modal.cast(), 1);
            gtk_window_fullscreen(modal.cast());
            gtk_window_present(modal.cast());
            wait_for("the Wayland modal becoming active", || {
                gtk_window_is_active(modal.cast()) != 0
            });
            settle();
            assert_ne!(gtk_widget_get_mapped(focus), 0);
            gtk_widget_destroy(modal);
            wait_for("Weston restoring focus to the modal owner", || {
                gtk_window_is_active(focus.cast()) != 0
            });

            // Weston kiosk activates a freshly mapped fullscreen surface without
            // compositor shortcuts or an otherwise privileged activation API.
            let peer = gtk_window_new(GTK_WINDOW_TOPLEVEL);
            gtk_window_fullscreen(peer.cast());
            gtk_window_present(peer.cast());
            wait_for(
                "the unrelated Wayland surface taking focus and hiding the owner",
                || gtk_window_is_active(peer.cast()) != 0 && gtk_widget_get_mapped(focus) == 0,
            );
            assert_eq!((*lookup(FOCUS)).window, focus);
            assert_eq!(CLOSES.get(), 0);
            gtk_widget_destroy(peer);
            window::sp_close(FOCUS);
            wait_for("the Wayland owner closing normally", || {
                lookup(FOCUS).is_null()
            });
            XCloseDisplay(x11);
            println!("PASS: native Wayland GTK3 WebKitGTK modal and unrelated focus notifications");
        }
    }

    #[test]
    #[ignore = "requires isolated Xvfb Openbox with XTEST"]
    fn gtk3_transient_hide_preserves_window_and_owned_modal() {
        unsafe {
            const FOCUS_WINDOW: i32 = 402;
            const PEER: i32 = 403;
            const CHILD: i32 = 404;
            let x11 = init();
            let escape = verify_escape(x11, c"GdkX11Display");

            assert_eq!(
                sp_linux_transient_hide_prepare(FOCUS_WINDOW, FOCUS_LOST | ESCAPE),
                1
            );
            let focus = create(FOCUS_WINDOW, c"Hide on focus loss");
            gtk_window_present(focus.cast());
            wait_for("the focus-enabled window becoming active", || {
                gtk_window_is_active(focus.cast()) != 0
            });
            assert_ne!(
                gtk_widget_get_mapped(escape),
                0,
                "Escape-only peer must survive losing focus"
            );
            let dialog = gtk_window_new(GTK_WINDOW_TOPLEVEL);
            gtk_window_set_default_size(dialog.cast(), 180, 90);
            gtk_window_set_transient_for(dialog.cast(), focus.cast());
            gtk_window_set_modal(dialog.cast(), 1);
            gtk_window_present(dialog.cast());
            wait_for("the owned modal taking focus", || {
                gtk_window_is_active(dialog.cast()) != 0
            });
            press(x11, &[], XK_Escape.into());
            settle();
            assert_ne!(
                gtk_widget_get_mapped(focus),
                0,
                "owned modal must keep its parent visible"
            );
            gtk_widget_destroy(dialog);
            gtk_window_present(focus.cast());
            wait_for("focus returning to the modal owner", || {
                gtk_window_is_active(focus.cast()) != 0
            });

            let child = create(CHILD, c"Owned companion");
            assert_eq!(window::sp_extra(CHILD, SP_OWNER, FOCUS_WINDOW, null()), 1);
            gtk_window_present(child.cast());
            wait_for("the managed child taking focus", || {
                gtk_window_is_active(child.cast()) != 0 && gtk_window_is_active(focus.cast()) == 0
            });
            settle();
            assert_ne!(
                gtk_widget_get_mapped(focus),
                0,
                "active owned child must preserve its owner"
            );

            assert_eq!(sp_linux_transient_hide_prepare(PEER, ESCAPE), 1);
            sp_linux_transient_hide_cancel(PEER);
            let peer = create(PEER, c"Ordinary peer");
            gtk_window_present(peer.cast());
            wait_for(
                "focus leaving the owned family and hiding only the configured owner",
                || gtk_window_is_active(peer.cast()) != 0 && gtk_widget_get_mapped(focus) == 0,
            );
            press(x11, &[], XK_Escape.into());
            settle();
            assert_ne!(
                gtk_widget_get_mapped(peer),
                0,
                "ordinary peers must retain Escape behavior"
            );
            assert_eq!((*lookup(FOCUS_WINDOW)).window, focus);
            assert_eq!((*lookup(CHILD)).window, child);
            assert_eq!(CLOSES.get(), 0);

            for id in [PEER, CHILD, FOCUS_WINDOW, ESCAPE_WINDOW] {
                window::sp_close(id);
            }
            wait_for("ordinary close completing", || {
                [PEER, CHILD, FOCUS_WINDOW, ESCAPE_WINDOW]
                    .into_iter()
                    .all(|id| lookup(id).is_null())
            });
            XCloseDisplay(x11);
            println!("PASS: X11 GTK3 WebKitGTK Escape and managed family focus hide, modal preservation, reshow and ordinary peer");
        }
    }
}
