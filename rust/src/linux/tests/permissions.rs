//! Exercise WebKit permission-request on a real app page with simulated devices only.
use super::super::{window::*, *};
use std::cell::Cell;
use std::ffi::CStr;
use std::ptr::null;

thread_local! {
    static STEP: Cell<i32> = const { Cell::new(0) };
}
const URL: &CStr = c"sharpite://localhost/index.html";
const HTML: &[u8] = br#"<!doctype html><script>
(async () => {
    const devices = navigator.mediaDevices;
    if (!devices) throw new Error('No mediaDevices in this context');
    const video = await devices.getUserMedia({video:true});
    const live = video.getVideoTracks().some(t => t.readyState === 'live');
    video.getTracks().forEach(t => t.stop());
    if (!live) throw new Error('No mock video track');
    try {
        const audio = await devices.getUserMedia({audio:true});
        audio.getTracks().forEach(t => t.stop());
        throw new Error('Mock microphone unexpectedly granted');
    } catch (e) {
        if (e.name !== 'NotAllowedError') throw e;
    }
    return 'passed';
})().catch(e => String(e)).then(result => window.webkit.messageHandlers.sharpite.postMessage(result));
</script>"#;

unsafe extern "C" fn event(id: i32, kind: i32, value: *const c_char, uri: *const c_char) -> i32 {
    if kind == SP_PERMISSION {
        let request = CStr::from_ptr(value);
        if request == c"enabled" {
            return 1;
        }
        if id == 1 && g_strcmp0(uri, URL.as_ptr()) == 0 {
            if request == c"camera" && STEP.get() == 0 {
                STEP.set(1);
                return 1;
            }
            if request == c"microphone" && STEP.get() == 1 {
                STEP.set(2);
                return 2;
            }
        }
        eprintln!("Unexpected permission request {request:?}");
        STEP.set(-1);
        return 2;
    }
    if kind == SP_MESSAGE {
        let message = CStr::from_ptr(value);
        if message == c"passed" && STEP.get() == 2 {
            STEP.set(3);
        } else {
            eprintln!(
                "WebKit mock device step {} returned {message:?}",
                STEP.get()
            );
        }
        sp_quit();
    }
    0
}

unsafe extern "C" fn asset(
    id: i32,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    context: *mut c_void,
    reply: sp_asset_reply_fn,
) {
    // Refuse to deliver any script unless the view has mock devices enabled.
    let settings = webkit_web_view_get_settings((*lookup(id)).view);
    assert_ne!(webkit_settings_get_enable_mock_capture_devices(settings), 0);
    reply.unwrap()(
        context,
        200,
        c"text/html".as_ptr(),
        null(),
        HTML.as_ptr().cast(),
        HTML.len() as i32,
        null(),
    );
}
unsafe extern "C" fn upload(_: i32, _: *const c_char, _: *mut c_void, _: sp_read_body_fn) -> i32 {
    0
}

pub(super) unsafe fn run() -> i32 {
    assert_ne!(sp_init(Some(event), Some(asset), Some(upload)), 0);
    assert_ne!(
        sp_create_window(
            1,
            c"Mock devices".as_ptr(),
            400,
            300,
            URL.as_ptr(),
            null(),
            0,
            0,
            c"".as_ptr(),
            0
        ),
        0
    );
    let settings = webkit_web_view_get_settings((*lookup(1)).view);
    webkit_settings_set_enable_mock_capture_devices(settings, 1);
    sp_run();
    assert_eq!(STEP.get(), 3);
    println!("PASS WebKitGTK mock camera allowed and mock microphone denied");
    0
}
