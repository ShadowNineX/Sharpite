//! GTK 4 UI-thread ownership and WebKitGTK 6 session construction.
use crate::gtk::*;
use std::{
    ffi::{c_char, CStr, CString},
    fs::{self, DirBuilder},
    io::ErrorKind,
    os::unix::{
        ffi::OsStrExt,
        fs::{DirBuilderExt, MetadataExt},
    },
    path::{Path, PathBuf},
    ptr::{null, NonNull},
};

pub(super) fn valid_profile_key(profile: &CStr) -> bool {
    let bytes = profile.to_bytes();
    (1..=255).contains(&bytes.len()) && bytes.iter().all(u8::is_ascii_alphanumeric)
}

fn profile_directory(base: &Path, key: &str) -> Result<PathBuf, &'static str> {
    if !base.is_absolute() {
        return Err("WebKit session data and cache paths must be absolute");
    }
    DirBuilder::new()
        .recursive(true)
        .mode(0o700)
        .create(base)
        .map_err(|_| "could not open the WebKit XDG directory")?;
    let mut path = base.to_owned();
    for component in ["sharpite", "profiles", key] {
        path.push(component);
        if let Err(error) = DirBuilder::new().mode(0o700).create(&path) {
            if error.kind() != ErrorKind::AlreadyExists {
                return Err("could not create the WebKit profile directory");
            }
        }
        // Avoid reusing a different profile through a redirected leaf or parent.
        if !fs::symlink_metadata(&path).is_ok_and(|metadata| metadata.is_dir()) {
            return Err("WebKit profile directories must be real directories");
        }
    }
    Ok(path)
}

/// A separate context lets each host register its own schemes.
pub(super) struct Context(NonNull<WebKitWebContext>);

impl Context {
    /// Call on the initialized GTK UI thread.
    pub(super) unsafe fn new() -> Result<Self, &'static str> {
        NonNull::new(webkit_web_context_new())
            .map(Self)
            .ok_or("could not create the WebKit GTK 4 context")
    }

    pub(super) fn as_ptr(&self) -> *mut WebKitWebContext {
        self.0.as_ptr()
    }
}

impl Drop for Context {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.as_ptr().cast()) };
    }
}

/// Views share a profile by using the same session.
pub(super) struct Session(NonNull<WebKitNetworkSession>);

impl Session {
    /// Call on the initialized GTK UI thread.
    pub(super) unsafe fn default_profile() -> Result<Self, &'static str> {
        let session = NonNull::new(webkit_network_session_get_default())
            .ok_or("could not get the default WebKit network session")?;
        g_object_ref(session.as_ptr().cast());
        Ok(Self(session))
    }

    /// Call on the initialized GTK UI thread.
    pub(super) unsafe fn ephemeral() -> Result<Self, &'static str> {
        NonNull::new(webkit_network_session_new_ephemeral())
            .map(Self)
            .ok_or("could not create an ephemeral WebKit network session")
    }

    /// Create a named session on the UI thread, using Sharpite's GTK profile layout.
    pub(super) unsafe fn named(profile: &CStr) -> Result<Self, &'static str> {
        if !valid_profile_key(profile) {
            return Err("invalid WebKit profile key");
        }
        let key = profile.to_str().map_err(|_| "invalid WebKit profile key")?;
        let data = g_get_user_data_dir();
        let cache = g_get_user_cache_dir();
        if data.is_null() || cache.is_null() {
            return Err("WebKit XDG directories are unavailable");
        }
        let data = profile_directory(
            Path::new(std::ffi::OsStr::from_bytes(CStr::from_ptr(data).to_bytes())),
            key,
        )?;
        let cache = profile_directory(
            Path::new(std::ffi::OsStr::from_bytes(
                CStr::from_ptr(cache).to_bytes(),
            )),
            key,
        )?;
        let cookies = data.join("cookies.sqlite");
        match fs::symlink_metadata(&cookies) {
            Ok(metadata) if metadata.is_file() && metadata.nlink() == 1 => {}
            Err(error) if error.kind() == ErrorKind::NotFound => {}
            _ => return Err("WebKit cookie database must be a regular file"),
        }
        let cookies = CString::new(cookies.as_os_str().as_bytes())
            .map_err(|_| "invalid WebKit cookie database path")?;
        let session = Self::persistent(&data, &cache)?;
        let manager = webkit_network_session_get_cookie_manager(session.as_ptr());
        if manager.is_null() {
            return Err("could not open the WebKit cookie manager");
        }
        webkit_cookie_manager_set_persistent_storage(
            manager,
            cookies.as_ptr(),
            WEBKIT_COOKIE_PERSISTENT_STORAGE_SQLITE,
        );
        Ok(session)
    }

    /// Call on the initialized GTK UI thread. Reuse this session for other
    /// views in the same profile.
    pub(super) unsafe fn persistent(data: &Path, cache: &Path) -> Result<Self, &'static str> {
        if !data.is_absolute() || !cache.is_absolute() {
            return Err("WebKit session data and cache paths must be absolute");
        }
        let data = CString::new(data.as_os_str().as_bytes())
            .map_err(|_| "invalid WebKit session data path")?;
        let cache = CString::new(cache.as_os_str().as_bytes())
            .map_err(|_| "invalid WebKit session cache path")?;
        NonNull::new(webkit_network_session_new(data.as_ptr(), cache.as_ptr()))
            .map(Self)
            .ok_or("could not create a persistent WebKit network session")
    }

    pub(super) fn as_ptr(&self) -> *mut WebKitNetworkSession {
        self.0.as_ptr()
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.as_ptr().cast()) };
    }
}

/// Owns the initial widget reference independently of its GTK parent.
pub(super) struct View(NonNull<WebKitWebView>);

#[derive(Clone, Copy)]
pub(super) enum HistoryDirection {
    Back,
    Forward,
}

impl View {
    /// Call on the initialized GTK UI thread.
    pub(super) unsafe fn new(context: &Context, session: &Session) -> Result<Self, &'static str> {
        let view = NonNull::new(
            g_object_new(
                webkit_web_view_get_type(),
                c"web-context".as_ptr(),
                context.as_ptr(),
                c"network-session".as_ptr(),
                session.as_ptr(),
                null::<c_char>(),
            )
            .cast::<WebKitWebView>(),
        )
        .ok_or("could not create the GTK 4 webview")?;
        g_object_ref_sink(view.as_ptr().cast());
        Ok(Self(view))
    }

    pub(super) fn as_ptr(&self) -> *mut WebKitWebView {
        self.0.as_ptr()
    }

    pub(super) fn set_zoom(&self, percent: i32) -> bool {
        if !(25..=500).contains(&percent) {
            return false;
        }
        unsafe { webkit_web_view_set_zoom_level(self.as_ptr(), f64::from(percent) / 100.0) };
        true
    }

    pub(super) fn history_uri(&self, direction: HistoryDirection) -> Option<&CStr> {
        unsafe {
            let list = NonNull::new(webkit_web_view_get_back_forward_list(self.as_ptr()))?;
            let item = match direction {
                HistoryDirection::Back => webkit_back_forward_list_get_back_item(list.as_ptr()),
                HistoryDirection::Forward => {
                    webkit_back_forward_list_get_forward_item(list.as_ptr())
                }
            };
            let item = NonNull::new(item)?;
            let uri = webkit_back_forward_list_item_get_uri(item.as_ptr());
            (!uri.is_null()).then(|| CStr::from_ptr(uri))
        }
    }

    pub(super) fn go(&self, direction: HistoryDirection) {
        unsafe {
            match direction {
                HistoryDirection::Back => webkit_web_view_go_back(self.as_ptr()),
                HistoryDirection::Forward => webkit_web_view_go_forward(self.as_ptr()),
            }
        }
    }
}

impl Drop for View {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.as_ptr().cast()) };
    }
}
