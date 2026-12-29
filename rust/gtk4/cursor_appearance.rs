use crate::gtk::*;
use std::{cell::RefCell, ffi::CStr, ptr::null_mut, rc::Rc};

struct Cursor(*mut GdkCursor);

impl Drop for Cursor {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.0.cast()) };
    }
}

impl Cursor {
    fn new(name: &CStr) -> Option<Rc<Self>> {
        let native = unsafe { gdk_cursor_new_from_name(name.as_ptr(), null_mut()) };
        if native.is_null() {
            return None;
        }
        let native = Self(native);
        // WebKit skips updates when its CSS cursor has the current widget
        // cursor's name. Give the override a separate name and let GDK fall
        // back to the requested native shape, including for a hidden cursor.
        let override_cursor =
            unsafe { gdk_cursor_new_from_name(c"sharpite-content-override".as_ptr(), native.0) };
        (!override_cursor.is_null()).then(|| Rc::new(Self(override_cursor)))
    }

    unsafe fn current(view: *mut GtkWidget) -> Option<Rc<Self>> {
        let cursor = unsafe { gtk_widget_get_cursor(view) };
        (!cursor.is_null()).then(|| {
            unsafe { g_object_ref(cursor.cast()) };
            Rc::new(Self(cursor))
        })
    }
}

#[derive(Default)]
struct State {
    icon: Option<Rc<Cursor>>,
    hidden: Option<Rc<Cursor>>,
    installed: Option<Rc<Cursor>>,
    base: Option<Rc<Cursor>>,
}

fn pointer(cursor: Option<&Rc<Cursor>>) -> *mut GdkCursor {
    cursor.map_or(null_mut(), |cursor| cursor.0)
}

#[derive(Default)]
pub(super) struct Appearance(RefCell<State>);

impl Appearance {
    /// # Safety
    /// The caller must keep this appearance's widget alive on the GTK thread for the call.
    pub unsafe fn set_icon(&self, view: *mut GtkWidget, name: Option<&CStr>) -> bool {
        let icon = match name {
            Some(name) if supported(name) => {
                let Some(cursor) = Cursor::new(name) else {
                    return false;
                };
                Some(cursor)
            }
            Some(_) => return false,
            None => None,
        };
        self.0.borrow_mut().icon = icon;
        unsafe { self.refresh(view) };
        true
    }

    /// # Safety
    /// The caller must keep this appearance's widget alive on the GTK thread for the call.
    pub unsafe fn set_visible(&self, view: *mut GtkWidget, visible: i32) -> bool {
        let hidden = match visible {
            1 => None,
            0 => {
                if self.0.borrow().hidden.is_some() {
                    return true;
                }
                let Some(cursor) = Cursor::new(c"none") else {
                    return false;
                };
                Some(cursor)
            }
            _ => return false,
        };
        self.0.borrow_mut().hidden = hidden;
        unsafe { self.refresh(view) };
        true
    }

    /// # Safety
    /// The caller must keep this appearance's widget alive on the GTK thread for the call.
    pub unsafe fn refresh(&self, view: *mut GtkWidget) {
        let current = unsafe { gtk_widget_get_cursor(view) };
        let target = {
            let mut state = self.0.borrow_mut();
            let desired = state.hidden.as_ref().or(state.icon.as_ref()).cloned();
            if desired.is_some()
                && (state.installed.is_none() || current != pointer(state.installed.as_ref()))
            {
                state.base = unsafe { Cursor::current(view) };
            }
            if desired.is_none() && state.installed.is_none() {
                return;
            }
            if desired.is_none() && current != pointer(state.installed.as_ref()) {
                state.installed = None;
                state.base = None;
                return;
            }
            let target = desired.clone().or_else(|| state.base.take());
            state.installed = desired;
            target
        };
        // Updating the widget can synchronously emit notify::cursor.
        let target = pointer(target.as_ref());
        if target != current {
            unsafe { gtk_widget_set_cursor(view, target) };
        }
    }
}

fn supported(name: &CStr) -> bool {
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
