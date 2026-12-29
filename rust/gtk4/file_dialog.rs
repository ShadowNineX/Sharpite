//! Open and save choosers for the private GTK 4 UI host.
use crate::{
    abi::{
        sp_reply_fn, SP_OPEN_FILE, SP_OPEN_FILES, SP_OPEN_FOLDER, SP_OPEN_FOLDERS, SP_SAVE_FILE,
    },
    file_dialog_filters::{parse_named_filters, NamedFilter},
    gtk::*,
    host::{dialog_parent, DialogParent},
};
use std::{
    cell::{Cell, RefCell},
    ffi::{c_char, c_void, CStr, CString, OsStr},
    io::ErrorKind,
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
    Files,
    Folder,
    Folders,
    Save,
}

impl Kind {
    fn from_abi(kind: i32) -> Option<Self> {
        match kind {
            SP_OPEN_FILE => Some(Self::File),
            SP_OPEN_FILES => Some(Self::Files),
            SP_OPEN_FOLDER => Some(Self::Folder),
            SP_OPEN_FOLDERS => Some(Self::Folders),
            SP_SAVE_FILE => Some(Self::Save),
            _ => None,
        }
    }

    fn filters(self) -> bool {
        matches!(self, Self::File | Self::Files | Self::Save)
    }

    fn accepts_path(self, path: &Path) -> bool {
        if !path.is_absolute() {
            return false;
        }
        match self {
            Self::File | Self::Files => path.is_file(),
            Self::Folder | Self::Folders => path.is_dir(),
            Self::Save => match path.metadata() {
                Ok(metadata) => metadata.is_file(),
                Err(error) if error.kind() == ErrorKind::NotFound => {
                    // A missing destination is valid. A broken link is not a new file.
                    path.parent().is_some_and(Path::is_dir)
                        && path
                            .symlink_metadata()
                            .is_err_and(|error| error.kind() == ErrorKind::NotFound)
                }
                Err(_) => false,
            },
        }
    }
}

enum Selection {
    Paths(Vec<Vec<u8>>),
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
    let utf8 = if kind.accepts_path(native) {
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

enum NativeSelection {
    File(Object<GFile>),
    Files(Object<GListModel>),
}

impl NativeSelection {
    unsafe fn paths(&self, kind: Kind) -> Option<Vec<Vec<u8>>> {
        match self {
            Self::File(file) => Some(vec![local_path(file, kind)?]),
            Self::Files(files) => {
                let count = g_list_model_get_n_items(files.as_ptr());
                if count == 0 {
                    return None;
                }
                let mut paths = Vec::new();
                paths.try_reserve_exact(count as usize).ok()?;
                for index in 0..count {
                    let file = Object::owned(g_list_model_get_item(files.as_ptr(), index).cast())?;
                    paths.push(local_path(&file, kind)?);
                }
                Some(paths)
            }
        }
    }
}

unsafe fn finish_selection(
    kind: Kind,
    dialog: *mut GtkFileDialog,
    result: *mut GAsyncResult,
    error: *mut *mut GError,
) -> Option<NativeSelection> {
    match kind {
        Kind::Files => Object::owned(gtk_file_dialog_open_multiple_finish(dialog, result, error))
            .map(NativeSelection::Files),
        Kind::Folders => Object::owned(gtk_file_dialog_select_multiple_folders_finish(
            dialog, result, error,
        ))
        .map(NativeSelection::Files),
        Kind::File => Object::owned(gtk_file_dialog_open_finish(dialog, result, error))
            .map(NativeSelection::File),
        Kind::Folder => Object::owned(gtk_file_dialog_select_folder_finish(dialog, result, error))
            .map(NativeSelection::File),
        Kind::Save => Object::owned(gtk_file_dialog_save_finish(dialog, result, error))
            .map(NativeSelection::File),
    }
}

unsafe extern "C" fn ready(source: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    let picker = Rc::from_raw(data.cast::<Picker>());
    let mut error = null_mut();
    let chosen = finish_selection(picker.kind, source.cast(), result, &mut error);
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
        chosen
            .as_ref()
            .and_then(|selection| selection.paths(picker.kind))
            .map_or(Selection::Unavailable, Selection::Paths)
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
    text: &CStr,
    directory: &CStr,
    groups: &[NamedFilter<'_>],
) -> Option<Selection> {
    let parent = dialog_parent(id)?;
    parent.with_window(|_| ())?;
    title.to_str().ok()?;
    let dialog = Object::owned(gtk_file_dialog_new())?;
    gtk_file_dialog_set_title(dialog.as_ptr(), title.as_ptr());
    gtk_file_dialog_set_modal(dialog.as_ptr(), 1);
    if matches!(kind, Kind::Save) && !text.is_empty() {
        let name = text.to_str().ok()?;
        if matches!(name, "." | "..") || name.contains(['/', '\\', ':']) {
            return None;
        }
        gtk_file_dialog_set_initial_name(dialog.as_ptr(), text.as_ptr());
    }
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
            Kind::Files => gtk_file_dialog_open_multiple,
            Kind::Folder => gtk_file_dialog_select_folder,
            Kind::Folders => gtk_file_dialog_select_multiple_folders,
            Kind::Save => gtk_file_dialog_save,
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
            Some(Selection::Paths(paths)) => {
                for path in paths {
                    reply(
                        context,
                        200,
                        c"text/plain".as_ptr(),
                        path.as_ptr().cast(),
                        path.len() as i32,
                    );
                }
            }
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
    text: *const c_char,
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
    let selection = Kind::from_abi(kind).and_then(|kind| {
        let suggested_name = or_empty(text);
        if kind.filters() && !extensions.is_empty() {
            let group = legacy_group(extensions)?;
            pick(id, kind, title, suggested_name, directory, &[group])
        } else {
            pick(id, kind, title, suggested_name, directory, &[])
        }
    });
    reply_selection(context, reply, selection);
}

#[no_mangle]
pub unsafe extern "C" fn sp_dialog_named_filters(
    id: i32,
    kind: i32,
    title: *const c_char,
    text: *const c_char,
    directory: *const c_char,
    groups: *const c_char,
    context: *mut c_void,
    reply: sp_reply_fn,
) {
    if reply.is_none() {
        return;
    }
    let selection = Kind::from_abi(kind)
        .filter(|kind| kind.filters() && !groups.is_null())
        .and_then(|kind| {
            let groups = parse_named_filters(CStr::from_ptr(groups))?;
            pick(
                id,
                kind,
                or_empty(title),
                or_empty(text),
                or_empty(directory),
                &groups,
            )
        });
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
            assert!(local_path(&missing, Kind::Save).is_some());
            let missing_parent = CString::new([path.to_bytes(), b"/destination"].concat()).unwrap();
            let missing_parent =
                Object::owned(g_file_new_for_path(missing_parent.as_ptr())).unwrap();
            assert!(local_path(&missing_parent, Kind::Save).is_none());
        }
    }

    #[test]
    fn multi_selection_rejects_an_invalid_batch_after_a_valid_path() {
        unsafe {
            let temp = std::env::temp_dir();
            let path = CString::new(temp.as_os_str().as_bytes()).unwrap();
            let local = Object::owned(g_file_new_for_path(path.as_ptr())).unwrap();
            let remote = Object::owned(g_file_new_for_uri(
                c"https://example.invalid/folder".as_ptr(),
            ))
            .unwrap();
            let files = Object::owned(g_list_store_new(g_file_get_type())).unwrap();
            g_list_store_append(files.as_ptr(), local.as_ptr().cast());
            g_list_store_append(files.as_ptr(), remote.as_ptr().cast());
            assert!(local_path(&local, Kind::Folders).is_some());
            let model = Object(NonNull::new(files.as_ptr().cast::<GListModel>()).unwrap());
            g_object_ref(model.as_ptr().cast());
            assert!(NativeSelection::Files(model).paths(Kind::Folders).is_none());
        }
    }
}
