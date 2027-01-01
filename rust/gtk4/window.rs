//! GTK 4 top-level window lifetime on the initialized UI thread.
use crate::{
    abi::{sp_window_info, SP_MAXIMIZE, SP_MINIMIZE, SP_RESTORE, SP_TOGGLE_MAXIMIZE},
    gtk::*,
    webview::View,
};
use std::{
    ffi::CStr,
    panic::{catch_unwind, AssertUnwindSafe},
    ptr::{null, null_mut, NonNull},
    rc::Rc,
};

pub(super) struct Window(NonNull<GtkWindow>);

type CloseRequest = Rc<dyn Fn() -> bool>;

impl Window {
    pub(super) fn as_ptr(&self) -> *mut GtkWindow {
        self.0.as_ptr()
    }

    /// Create a hidden window and attach an unparented WebKit view.
    ///
    /// Call on the initialized GTK UI thread.
    pub(super) unsafe fn new(
        view: &View,
        title: &CStr,
        width: i32,
        height: i32,
    ) -> Result<Self, &'static str> {
        let child = view.as_ptr().cast();
        if !gtk_widget_get_parent(child).is_null() {
            return Err("the GTK 4 webview already has a parent");
        }
        let window = NonNull::new(gtk_window_new().cast::<GtkWindow>())
            .ok_or("could not create the GTK 4 window")?;
        // GTK keeps its own reference until destruction.
        g_object_ref(window.as_ptr().cast());
        gtk_window_set_child(window.as_ptr(), child);
        gtk_window_set_title(window.as_ptr(), title.as_ptr());
        gtk_window_set_default_size(window.as_ptr(), width, height);
        Ok(Self(window))
    }

    /// Register a close decision. Return true to keep the window open.
    pub(super) fn on_close_request(
        &self,
        callback: impl Fn() -> bool + 'static,
    ) -> Result<(), &'static str> {
        let callback: CloseRequest = Rc::new(callback);
        let data = Box::into_raw(Box::new(callback)).cast();
        let handler = unsafe {
            g_signal_connect_data(
                self.0.as_ptr().cast(),
                c"close-request".as_ptr(),
                Some(std::mem::transmute::<
                    unsafe extern "C" fn(*mut GtkWindow, gpointer) -> gboolean,
                    unsafe extern "C" fn(),
                >(close_request)),
                data,
                Some(drop_close_request),
                0,
            )
        };
        if handler == 0 {
            return Err("could not register the GTK 4 window close handler");
        }
        Ok(())
    }

    pub(super) fn present(&self) {
        unsafe { gtk_window_present(self.0.as_ptr()) };
    }

    pub(super) fn hide(&self) {
        unsafe { gtk_widget_set_visible(self.0.as_ptr().cast(), 0) };
    }

    pub(super) fn set_title(&self, title: &CStr) -> bool {
        unsafe {
            gtk_window_set_title(self.0.as_ptr(), title.as_ptr());
            let actual = gtk_window_get_title(self.0.as_ptr());
            !actual.is_null() && CStr::from_ptr(actual) == title
        }
    }

    pub(super) fn set_owner(&self, owner: Option<&Self>) -> bool {
        let window = self.0.as_ptr();
        let parent = owner.map_or(null_mut(), |owner| owner.0.as_ptr());
        unsafe {
            let mut ancestor = parent;
            while !ancestor.is_null() {
                if ancestor == window {
                    return false;
                }
                ancestor = gtk_window_get_transient_for(ancestor);
            }
            if gtk_window_get_transient_for(window) != parent {
                gtk_window_set_transient_for(window, parent);
            }
            gtk_window_get_transient_for(window) == parent
        }
    }

    pub(super) fn set_size(&self, width: i32, height: i32) -> bool {
        if width <= 0 || height <= 0 {
            return false;
        }
        // GTK sizes the logical toplevel. Client-side decorations can take
        // space from the WebKit allocation reported by inspect after mapping.
        unsafe { gtk_window_set_default_size(self.0.as_ptr(), width, height) };
        true
    }

    pub(super) fn set_resizable(&self, resizable: bool) -> bool {
        unsafe {
            gtk_window_set_resizable(self.0.as_ptr(), resizable as gboolean);
            gtk_window_get_resizable(self.0.as_ptr()) == resizable as gboolean
        }
    }

    pub(super) fn set_decorated(&self, decorated: bool) -> bool {
        unsafe { gtk_window_set_decorated(self.0.as_ptr(), decorated as gboolean) };
        self.is_decorated() == decorated
    }

    pub(super) fn is_decorated(&self) -> bool {
        unsafe { gtk_window_get_decorated(self.0.as_ptr()) != 0 }
    }

    // GTK queues the initial state for an unmapped window and asks the
    // compositor for a mapped one. Inspect reads the acknowledged state.
    pub(super) fn request_fullscreen(&self, enabled: bool) {
        unsafe {
            if enabled {
                gtk_window_fullscreen(self.0.as_ptr());
            } else {
                gtk_window_unfullscreen(self.0.as_ptr());
            }
        }
    }

    pub(super) fn action(&self, action: i32) {
        if !self.is_visible() {
            return;
        }
        unsafe {
            let window = self.0.as_ptr();
            let Some(toplevel) = self.toplevel() else {
                return;
            };
            let backend = self.backend();
            let x11 = backend == Some(c"GdkX11Display");
            if !x11 && backend != Some(c"GdkWaylandDisplay") {
                return;
            }
            let state = gdk_toplevel_get_state(toplevel.as_ptr());
            match action {
                SP_MINIMIZE if x11 && supports(toplevel, CAP_MINIMIZE) => {
                    gtk_window_minimize(window)
                }
                SP_MAXIMIZE if supports(toplevel, CAP_MAXIMIZE) => gtk_window_maximize(window),
                SP_RESTORE => {
                    if x11 && state & GDK_TOPLEVEL_STATE_MINIMIZED != 0 {
                        gtk_window_unminimize(window);
                    }
                    if state & GDK_TOPLEVEL_STATE_MAXIMIZED != 0 {
                        gtk_window_unmaximize(window);
                    }
                }
                SP_TOGGLE_MAXIMIZE if supports(toplevel, CAP_MAXIMIZE) => {
                    if state & GDK_TOPLEVEL_STATE_MAXIMIZED != 0 {
                        gtk_window_unmaximize(window);
                    } else {
                        gtk_window_maximize(window);
                    }
                }
                // GTK4 interactive drag requires a trusted input event. The
                // private host currently has no such event context.
                _ => {}
            }
        }
    }

    pub(super) fn inspect(&self, view: &View) -> sp_window_info {
        unsafe {
            let window = self.0.as_ptr();
            let widget = window.cast();
            let view = view.as_ptr();
            let mut width = gtk_widget_get_width(view.cast());
            let mut height = gtk_widget_get_height(view.cast());
            if width <= 0 || height <= 0 {
                gtk_window_get_default_size(window, &mut width, &mut height);
            }
            let state = self
                .toplevel()
                .map_or(0, |surface| gdk_toplevel_get_state(surface.as_ptr()));
            let x11 = self.backend() == Some(c"GdkX11Display");
            sp_window_info {
                // GTK4's portable APIs don't expose global window coordinates.
                x: 0,
                y: 0,
                width,
                height,
                visible: gtk_widget_get_visible(widget),
                focused: gtk_window_is_active(window),
                minimized: (x11 && state & GDK_TOPLEVEL_STATE_MINIMIZED != 0) as i32,
                maximized: (state & GDK_TOPLEVEL_STATE_MAXIMIZED != 0) as i32,
                fullscreen: (state & GDK_TOPLEVEL_STATE_FULLSCREEN != 0) as i32,
                topmost: (x11 && state & GDK_TOPLEVEL_STATE_ABOVE != 0) as i32,
                resizable: gtk_window_get_resizable(window),
                zoom: (webkit_web_view_get_zoom_level(view) * 100.0 + 0.5) as i32,
                can_back: 0,
                can_forward: 0,
            }
        }
    }

    pub(super) unsafe fn toplevel(&self) -> Option<NonNull<GdkToplevel>> {
        NonNull::new(gtk_native_get_surface(self.0.as_ptr().cast()).cast())
    }

    unsafe fn backend(&self) -> Option<&CStr> {
        let display = gtk_widget_get_display(self.0.as_ptr().cast());
        (!display.is_null()).then(|| CStr::from_ptr(g_type_name_from_instance(display.cast())))
    }

    pub(super) fn request_close(&self) {
        unsafe { gtk_window_close(self.0.as_ptr()) };
    }

    pub(super) fn is_visible(&self) -> bool {
        unsafe { gtk_widget_get_visible(self.0.as_ptr().cast()) != 0 }
    }
}

// GTK 4.20 added the GdkToplevel:capabilities flags. Discover the property at
// runtime so GTK 4.14/Ubuntu 24.04 can still submit traditional GTK requests.
const CAP_MAXIMIZE: u32 = 1 << 4;
const CAP_MINIMIZE: u32 = 1 << 6;

unsafe fn supports(toplevel: NonNull<GdkToplevel>, capability: u32) -> bool {
    let instance = toplevel.as_ptr().cast::<GTypeInstance>();
    let class = (*instance).g_class.cast();
    if g_object_class_find_property(class, c"capabilities".as_ptr()).is_null() {
        return true;
    }
    let mut flags = 0u32;
    g_object_get(
        instance.cast(),
        c"capabilities".as_ptr(),
        &mut flags as *mut u32,
        null::<std::ffi::c_char>(),
    );
    flags & capability != 0
}

impl Drop for Window {
    fn drop(&mut self) {
        unsafe {
            gtk_window_destroy(self.0.as_ptr());
            g_object_unref(self.0.as_ptr().cast());
        }
    }
}

unsafe extern "C" fn close_request(_: *mut GtkWindow, data: gpointer) -> gboolean {
    // User code may close or drop the window while GTK is emitting the signal.
    let callback = Rc::clone(&*data.cast::<CloseRequest>());
    catch_unwind(AssertUnwindSafe(|| callback())).unwrap_or(true) as gboolean
}

unsafe extern "C" fn drop_close_request(data: gpointer, _: *mut GClosure) {
    drop(Box::from_raw(data.cast::<CloseRequest>()));
}
