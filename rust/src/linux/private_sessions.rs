//! Per-window opt-in staged before GTK constructs a WebKit view.
use super::*;
use std::{cell::RefCell, collections::HashSet, ptr::NonNull};

thread_local! {
    static PENDING: RefCell<HashSet<i32>> = RefCell::new(HashSet::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_private_webview_prepare(id: i32) -> i32 {
    if WINDOWS.is_null() || CHROMIUM != 0 || QUITTING != 0 || id <= 0 || !lookup(id).is_null() {
        return 0;
    }
    PENDING.with_borrow_mut(|ids| ids.insert(id) as i32)
}

#[no_mangle]
pub extern "C" fn sp_private_webview_cancel(id: i32) {
    take(id);
}

pub(super) fn take(id: i32) -> bool {
    PENDING.with_borrow_mut(|ids| ids.remove(&id))
}

pub(super) fn clear() {
    PENDING.with_borrow_mut(HashSet::clear);
}

// The view takes its own reference to the supplied context. Keep the
// constructor's reference until setup finishes, including failure paths.
pub(super) struct EphemeralContext(NonNull<WebKitWebContext>);

impl EphemeralContext {
    pub(super) unsafe fn new() -> Option<Self> {
        let context = Self(NonNull::new(webkit_web_context_new_ephemeral())?);
        if webkit_web_context_is_ephemeral(context.as_ptr()) == 0 {
            return None;
        }
        assets::register_assets(context.as_ptr());
        Some(context)
    }

    pub(super) fn as_ptr(&self) -> *mut WebKitWebContext {
        self.0.as_ptr()
    }
}

impl Drop for EphemeralContext {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.as_ptr().cast()) }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        ffi::CStr,
        ptr::null,
        time::{Duration, Instant},
    };

    unsafe extern "C" fn event(_: i32, _: i32, _: *const c_char, _: *const c_char) -> i32 {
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

    #[test]
    #[ignore = "requires an isolated graphical Linux session and private XDG directories"]
    fn private_webviews_use_fresh_contexts_and_preserve_named_profiles() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        unsafe {
            assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
            let open = |id, profile: &CStr| {
                assert_eq!(
                    sp_create_window(
                        id,
                        c"Sharpite private webview fixture".as_ptr(),
                        200,
                        160,
                        c"about:blank".as_ptr(),
                        null(),
                        0,
                        0,
                        profile.as_ptr(),
                        0,
                    ),
                    1
                );
                let view = (*lookup(id)).view;
                let context = webkit_web_view_get_context(view);
                assert!(!context.is_null());
                let deadline = Instant::now() + Duration::from_secs(5);
                while webkit_web_view_is_loading(view) != 0 {
                    g_main_context_iteration(null_mut(), 0);
                    assert!(
                        Instant::now() < deadline,
                        "fixture window did not finish loading"
                    );
                    std::thread::sleep(Duration::from_millis(5));
                }
                (view, context)
            };
            let profile = c"PrivateSessionFixture";
            let (_, default) = open(5, c"");
            assert_eq!(default, webkit_web_context_get_default());
            assert_eq!(webkit_web_context_is_ephemeral(default), 0);
            let (_, shared) = open(1, profile);
            assert_eq!(webkit_web_context_is_ephemeral(shared), 0);
            assert_eq!(sp_private_webview_prepare(1), 0);
            assert_eq!(sp_private_webview_prepare(0), 0);

            assert_eq!(sp_private_webview_prepare(2), 1);
            assert_eq!(sp_private_webview_prepare(2), 0);
            let (first_view, first) = open(2, profile);
            assert_eq!(sp_private_webview_prepare(3), 1);
            let (second_view, second) = open(3, profile);
            assert_ne!(first, second);
            assert_ne!(first, shared);
            assert_ne!(second, shared);
            for (view, context) in [(first_view, first), (second_view, second)] {
                assert_ne!(webkit_web_context_is_ephemeral(context), 0);
                assert_ne!(webkit_web_view_is_ephemeral(view), 0);
                assert_ne!(
                    webkit_security_manager_uri_scheme_is_secure(
                        webkit_web_context_get_security_manager(context),
                        c"sharpite-asset".as_ptr(),
                    ),
                    0
                );
            }

            assert_eq!(sp_private_webview_prepare(4), 1);
            sp_private_webview_cancel(4);
            assert_eq!(open(4, profile).1, shared);
            assert_eq!(sp_private_webview_prepare(6), 1);
            assert_eq!(
                sp_create_window(
                    6,
                    null(),
                    200,
                    160,
                    null(),
                    null(),
                    0,
                    0,
                    profile.as_ptr(),
                    0
                ),
                0
            );
            assert_eq!(open(6, profile).1, shared);
            let close = |id| {
                sp_close(id);
                let deadline = Instant::now() + Duration::from_secs(5);
                while !lookup(id).is_null() {
                    g_main_context_iteration(null_mut(), 0);
                    assert!(Instant::now() < deadline, "fixture window did not close");
                    std::thread::sleep(Duration::from_millis(5));
                }
            };
            close(2);
            assert_eq!(open(2, profile).1, shared);
            for id in [1, 2, 3, 4, 5, 6] {
                close(id);
            }
            sp_quit();
            while g_main_context_iteration(null_mut(), 0) != 0 {}
            println!("PASS: fresh ephemeral GTK3 windows and unchanged shared profiles");
        }
    }
}
