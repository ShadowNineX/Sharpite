//! WebKit media permission routing for trusted, isolated GTK4 app views.
use crate::{gtk::*, host};
use std::{
    cell::Cell,
    ffi::{c_ulong, CStr},
};

pub(super) struct Connection {
    view: *mut WebKitWebView,
    signal: c_ulong,
    revision: Cell<u64>,
}

impl Connection {
    /// # Safety
    /// The caller must pass a live WebKit view on its GTK thread.
    pub(super) unsafe fn new(view: *mut WebKitWebView, id: i32) -> Option<Self> {
        let signal = g_signal_connect_data(
            view.cast(),
            c"permission-request".as_ptr(),
            Some(std::mem::transmute::<
                unsafe extern "C" fn(
                    *mut WebKitWebView,
                    *mut WebKitPermissionRequest,
                    gpointer,
                ) -> gboolean,
                unsafe extern "C" fn(),
            >(request)),
            id as isize as gpointer,
            None,
            0,
        );
        if signal == 0 {
            return None;
        }
        g_object_ref(view.cast());
        Some(Self {
            view,
            signal,
            revision: Cell::new(0),
        })
    }

    pub(super) fn revision(&self) -> u64 {
        self.revision.get()
    }

    pub(super) fn invalidate(&self) {
        self.revision.set(self.revision.get().wrapping_add(1));
    }

    pub(super) fn resolve(&self, revision: u64, decision: i32) -> i32 {
        decision_for_revision(revision, self.revision(), decision)
    }
}

impl Drop for Connection {
    fn drop(&mut self) {
        unsafe {
            g_signal_handler_disconnect(self.view.cast(), self.signal);
            g_object_unref(self.view.cast());
        }
    }
}

fn media_kind(audio: bool, video: bool, display: bool) -> Option<&'static CStr> {
    match (audio, video, display) {
        (true, false, false) => Some(c"microphone"),
        (false, true, false) => Some(c"camera"),
        (true, true, false) => Some(c"camera+microphone"),
        _ => None,
    }
}

fn decision_for_revision(original: u64, current: u64, decision: i32) -> i32 {
    if original == current {
        decision
    } else {
        2
    }
}

unsafe extern "C" fn request(
    view: *mut WebKitWebView,
    request: *mut WebKitPermissionRequest,
    data: gpointer,
) -> gboolean {
    if g_type_check_instance_is_a(
        request.cast(),
        webkit_user_media_permission_request_get_type(),
    ) == 0
    {
        return 0;
    }
    let media = request.cast::<WebKitUserMediaPermissionRequest>();
    let kind = media_kind(
        webkit_user_media_permission_is_for_audio_device(media) != 0,
        webkit_user_media_permission_is_for_video_device(media) != 0,
        webkit_user_media_permission_is_for_display_device(media) != 0,
    );
    // Managed code can reenter GTK and close or navigate this view.
    g_object_ref(request.cast());
    let decision = kind.map_or(2, |kind| {
        host::media_permission(data as isize as i32, view, kind)
    });
    match decision {
        0 => {}
        1 => webkit_permission_request_allow(request),
        _ => webkit_permission_request_deny(request),
    }
    g_object_unref(request.cast());
    (decision != 0).into()
}

#[no_mangle]
pub extern "C" fn sp_webview_permission_version() -> i32 {
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn media_classification_denies_empty_and_any_display_request() {
        assert_eq!(media_kind(true, false, false), Some(c"microphone"));
        assert_eq!(media_kind(false, true, false), Some(c"camera"));
        assert_eq!(media_kind(true, true, false), Some(c"camera+microphone"));
        assert_eq!(media_kind(false, false, false), None);
        for audio in [false, true] {
            for video in [false, true] {
                assert_eq!(media_kind(audio, video, true), None);
            }
        }
    }

    #[test]
    fn new_navigation_rejects_an_old_allow_even_with_the_same_uri() {
        assert_eq!(decision_for_revision(1, 1, 1), 1);
        assert_eq!(decision_for_revision(1, 1, 0), 0);
        assert_eq!(decision_for_revision(1, 2, 1), 2);
        assert_eq!(decision_for_revision(1, 2, 0), 2);
    }
}
