//! GTK 4 top-level window lifetime on the initialized UI thread.
use crate::{gtk::*, webview::View};
use std::{
    ffi::CStr,
    panic::{catch_unwind, AssertUnwindSafe},
    ptr::NonNull,
    rc::Rc,
};

pub(super) struct Window(NonNull<GtkWindow>);

type CloseRequest = Rc<dyn Fn() -> bool>;

impl Window {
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

    pub(super) fn request_close(&self) {
        unsafe { gtk_window_close(self.0.as_ptr()) };
    }

    pub(super) fn is_visible(&self) -> bool {
        unsafe { gtk_widget_get_visible(self.0.as_ptr().cast()) != 0 }
    }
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
