//! Single-file and single-folder choosers for the private GTK 4 UI host.
use crate::{
    abi::{sp_reply_fn, SP_OPEN_FILE, SP_OPEN_FOLDER},
    file_dialog_filters::{parse_named_filters, NamedFilter},
    gtk::*,
    host::{dialog_parent, DialogParent},
};
use std::{
    cell::{Cell, RefCell},
    ffi::{c_char, c_void, CStr, CString, OsStr},
    os::unix::ffi::OsStrExt,
    path::Path,
    ptr::{null, null_mut, NonNull},
    rc::Rc,
    time::{Duration, Instant},
};

struct Object<T>(NonNull<T>);

impl<T> Object<T> {
    unsafe fn owned(pointer: *mut T) -> Option<Self> {
        NonNull::new(pointer).map(Self)
    }

    fn as_ptr(&self) -> *mut T {
        self.0.as_ptr()
    }
}

impl<T> Drop for Object<T> {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.0.as_ptr().cast()) };
    }
}

#[derive(Clone, Copy)]
enum Kind {
    File,
    Folder,
}

enum Selection {
    Path(Vec<u8>),
    Cancelled,
    Unavailable,
}

struct Picker {
    parent: DialogParent,
    kind: Kind,
    cancel: Object<GCancellable>,
    main_loop: NonNull<GMainLoop>,
    timer: Cell<u32>,
    cancelling: Cell<Option<Instant>>,
    finished: Cell<bool>,
    result: RefCell<Option<Selection>>,
}

impl Picker {
    fn finish(&self, result: Selection) {
        if !self.finished.replace(true) {
            self.result.replace(Some(result));
            unsafe { g_main_loop_quit(self.main_loop.as_ptr()) };
        }
    }

    fn remove_timer(&self) {
        let timer = self.timer.replace(0);
        if timer != 0 {
            unsafe { g_source_remove(timer) };
        }
    }
}

impl Drop for Picker {
    fn drop(&mut self) {
        self.remove_timer();
        unsafe { g_main_loop_unref(self.main_loop.as_ptr()) };
    }
}

unsafe extern "C" fn watch_parent(data: gpointer) -> gboolean {
    let picker = &*data.cast::<Picker>();
    if let Some(started) = picker.cancelling.get() {
        if started.elapsed() >= Duration::from_millis(250) {
            picker.timer.set(0);
            picker.finish(Selection::Cancelled);
            return 0;
        }
    } else if picker.parent.with_window(|_| ()).is_none() {
        // Owner teardown can be queued behind the call currently running the
        // nested loop. Cancel from this independently dispatched source.
        picker.cancelling.set(Some(Instant::now()));
        g_cancellable_cancel(picker.cancel.as_ptr());
    }
    1
}

unsafe fn local_path(file: &Object<GFile>, kind: Kind) -> Option<Vec<u8>> {
    if g_file_is_native(file.as_ptr()) == 0 {
        return None;
    }
    let path = g_file_get_path(file.as_ptr());
    if path.is_null() {
        return None;
    }
    let native = Path::new(OsStr::from_bytes(CStr::from_ptr(path).to_bytes()));
    let valid = native.is_absolute()
        && native.metadata().is_ok_and(|metadata| match kind {
            Kind::File => metadata.is_file(),
            Kind::Folder => metadata.is_dir(),
        });
    let utf8 = if valid {
        g_filename_to_utf8(path, -1, null_mut(), null_mut(), null_mut())
    } else {
        null_mut()
    };
    g_free(path.cast());
    if utf8.is_null() {
        return None;
    }
    let bytes = CStr::from_ptr(utf8).to_bytes().to_vec();
    g_free(utf8.cast());
    i32::try_from(bytes.len()).ok().map(|_| bytes)
}

unsafe extern "C" fn ready(source: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let picker = Rc::from_raw(data.cast::<Picker>());
    let mut error = null_mut();
    let file = Object::owned(match picker.kind {
        Kind::File => gtk_file_dialog_open_finish(source.cast(), result, &mut error),
        Kind::Folder => gtk_file_dialog_select_folder_finish(source.cast(), result, &mut error),
    });
    let dismissed = !error.is_null()
        && (g_error_matches(
            error,
            gtk_dialog_error_quark(),
            GTK_DIALOG_ERROR_DISMISSED as i32,
        ) != 0
            || g_error_matches(
                error,
                gtk_dialog_error_quark(),
                GTK_DIALOG_ERROR_CANCELLED as i32,
            ) != 0
            || g_error_matches(error, g_io_error_quark(), G_IO_ERROR_CANCELLED as i32) != 0);
    if !error.is_null() {
        g_error_free(error);
    }
    let outcome = if dismissed
        || picker.cancelling.get().is_some()
        || picker.parent.with_window(|_| ()).is_none()
    {
        Selection::Cancelled
    } else {
        file.as_ref()
            .and_then(|file| local_path(file, picker.kind))
            .map_or(Selection::Unavailable, Selection::Path)
    };
    picker.finish(outcome);
}

unsafe fn initial_folder(dialog: &Object<GtkFileDialog>, directory: &CStr) {
    if directory.is_empty() || directory.to_str().is_err() {
        return;
    }
    let path = g_filename_from_utf8(directory.as_ptr(), -1, null_mut(), null_mut(), null_mut());
    if path.is_null() {
        return;
    }
    let native = Path::new(OsStr::from_bytes(CStr::from_ptr(path).to_bytes()));
    if native.is_absolute() && !native.as_os_str().as_bytes().starts_with(b"//") && native.is_dir()
    {
        if let Some(file) = Object::owned(g_file_new_for_path(path)) {
            gtk_file_dialog_set_initial_folder(dialog.as_ptr(), file.as_ptr());
        }
    }
    g_free(path.cast());
}

unsafe fn set_filters(dialog: &Object<GtkFileDialog>, groups: &[NamedFilter<'_>]) -> Option<()> {
    if groups.is_empty() {
        return Some(());
    }
    let filters = Object::owned(g_list_store_new(gtk_file_filter_get_type()))?;
    for (index, group) in groups.iter().enumerate() {
        let filter = Object::owned(gtk_file_filter_new())?;
        let name = CString::new(group.name).ok()?;
        gtk_file_filter_set_name(filter.as_ptr(), name.as_ptr());
        for extension in group.extensions.split(',') {
            let suffix = CString::new(extension).ok()?;
            gtk_file_filter_add_suffix(filter.as_ptr(), suffix.as_ptr());
        }
        g_list_store_append(filters.as_ptr(), filter.as_ptr().cast());
        if index == 0 {
            gtk_file_dialog_set_default_filter(dialog.as_ptr(), filter.as_ptr());
        }
    }
    gtk_file_dialog_set_filters(dialog.as_ptr(), filters.as_ptr().cast());
    Some(())
}

unsafe fn pick(
    id: i32,
    kind: Kind,
    title: &CStr,
    directory: &CStr,
    groups: &[NamedFilter<'_>],
) -> Option<Selection> {
    let parent = dialog_parent(id)?;
    parent.with_window(|_| ())?;
    title.to_str().ok()?;
    let dialog = Object::owned(gtk_file_dialog_new())?;
    gtk_file_dialog_set_title(dialog.as_ptr(), title.as_ptr());
    gtk_file_dialog_set_modal(dialog.as_ptr(), 1);
    initial_folder(&dialog, directory);
    set_filters(&dialog, groups)?;
    let picker = Rc::new(Picker {
        parent,
        kind,
        cancel: Object::owned(g_cancellable_new())?,
        main_loop: NonNull::new(g_main_loop_new(null_mut(), 0))?,
        timer: Cell::new(0),
        cancelling: Cell::new(None),
        finished: Cell::new(false),
        result: RefCell::new(None),
    });
    picker.parent.with_window(|parent| {
        // The GLib operation owns an independent Rc and never sees the ABI reply token.
        let data = Rc::into_raw(Rc::clone(&picker)).cast_mut().cast();
        let open = match kind {
            Kind::File => gtk_file_dialog_open,
            Kind::Folder => gtk_file_dialog_select_folder,
        };
        open(
            dialog.as_ptr(),
            parent.as_ptr(),
            picker.cancel.as_ptr(),
            Some(ready),
            data,
        );
    })?;
    picker.timer.set(g_timeout_add(
        50,
        Some(watch_parent),
        Rc::as_ptr(&picker).cast_mut().cast(),
    ));
    if !picker.finished.get() {
        g_main_loop_run(picker.main_loop.as_ptr());
    }
    picker.remove_timer();
    picker.result.take()
}

unsafe fn or_empty<'a>(value: *const c_char) -> &'a CStr {
    if value.is_null() {
        c""
    } else {
        CStr::from_ptr(value)
    }
}

unsafe fn reply_selection(context: *mut c_void, reply: sp_reply_fn, selection: Option<Selection>) {
    if let Some(reply) = reply {
        match selection {
            Some(Selection::Path(path)) => reply(
                context,
                200,
                c"text/plain".as_ptr(),
                path.as_ptr().cast(),
                path.len() as i32,
            ),
            Some(Selection::Cancelled) => reply(context, 204, null(), null(), 0),
            Some(Selection::Unavailable) | None => reply(context, 500, null(), null(), 0),
        }
    }
}

fn legacy_group(extensions: &CStr) -> Option<NamedFilter<'_>> {
    let extensions = extensions.to_str().ok()?;
    for (index, suffix) in extensions.split(',').enumerate() {
        if index >= 64
            || !(1..=32).contains(&suffix.len())
            || !suffix.bytes().all(|c| c.is_ascii_alphanumeric())
        {
            return None;
        }
    }
    Some(NamedFilter {
        name: extensions,
        extensions,
    })
}

#[no_mangle]
pub unsafe extern "C" fn sp_dialog_ex(
    id: i32,
    kind: i32,
    title: *const c_char,
    _: *const c_char,
    directory: *const c_char,
    extensions: *const c_char,
    context: *mut c_void,
    reply: sp_reply_fn,
) {
    if reply.is_none() {
        return;
    }
    let title = or_empty(title);
    let directory = or_empty(directory);
    let extensions = or_empty(extensions);
    let selection = match kind {
        SP_OPEN_FILE if extensions.is_empty() => pick(id, Kind::File, title, directory, &[]),
        SP_OPEN_FILE => legacy_group(extensions)
            .and_then(|group| pick(id, Kind::File, title, directory, &[group])),
        SP_OPEN_FOLDER => pick(id, Kind::Folder, title, directory, &[]),
        _ => None,
    };
    reply_selection(context, reply, selection);
}

#[no_mangle]
pub unsafe extern "C" fn sp_dialog_named_filters(
    id: i32,
    kind: i32,
    title: *const c_char,
    _: *const c_char,
    directory: *const c_char,
    groups: *const c_char,
    context: *mut c_void,
    reply: sp_reply_fn,
) {
    if reply.is_none() {
        return;
    }
    let selection = if kind == SP_OPEN_FILE && !groups.is_null() {
        parse_named_filters(CStr::from_ptr(groups)).and_then(|groups| {
            pick(
                id,
                Kind::File,
                or_empty(title),
                or_empty(directory),
                &groups,
            )
        })
    } else {
        None
    };
    reply_selection(context, reply, selection);
}

#[no_mangle]
pub unsafe extern "C" fn sp_dialog(
    id: i32,
    kind: i32,
    title: *const c_char,
    text: *const c_char,
    context: *mut c_void,
    reply: sp_reply_fn,
) {
    sp_dialog_ex(id, kind, title, text, null(), null(), context, reply);
}

#[no_mangle]
pub unsafe extern "C" fn sp_pick_file(id: i32, context: *mut c_void, reply: sp_reply_fn) {
    sp_dialog(id, SP_OPEN_FILE, c"Open".as_ptr(), null(), context, reply);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn chooser_rejects_non_local_and_nonexistent_selections() {
        unsafe {
            let remote =
                Object::owned(g_file_new_for_uri(c"https://example.invalid/file".as_ptr()))
                    .unwrap();
            assert!(local_path(&remote, Kind::File).is_none());
            let random = g_uuid_string_random();
            let path = std::env::temp_dir().join(CStr::from_ptr(random).to_str().unwrap());
            g_free(random.cast());
            assert!(!path.exists());
            let path = CString::new(path.as_os_str().as_bytes()).unwrap();
            let missing = Object::owned(g_file_new_for_path(path.as_ptr())).unwrap();
            assert!(local_path(&missing, Kind::File).is_none());
            assert!(local_path(&missing, Kind::Folder).is_none());
        }
    }
}
