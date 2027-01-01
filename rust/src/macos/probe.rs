//! Opt-in native AppKit integration probe; called on the main thread by the CI runner.
use super::{
    app_icon, content_protection, delegate, download_policy, entry, first_mouse, fullscreen_target,
    inactive_scheduling, link_preview, notch, web_inspector, webview, window, window_background,
};
use crate::abi::*;
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
    sel,
};
use objc2_app_kit::NSWindowCollectionBehavior;
use objc2_foundation::{NSPoint, NSRect, NSSize, NSString};
use std::{
    ffi::{c_char, c_void},
    ptr,
    sync::atomic::{AtomicUsize, Ordering},
    time::{Duration, Instant},
};
static CHANGES: AtomicUsize = AtomicUsize::new(0);

unsafe fn app_icon_pixels() -> Vec<u8> {
    use objc2_app_kit::NSImage;
    use objc2_core_graphics::{
        kCGColorSpaceSRGB, CGBitmapContextCreate, CGColorSpace, CGContext, CGImageAlphaInfo,
        CGImageByteOrderInfo,
    };

    const SIZE: usize = 64;
    let app: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
    let icon: *mut NSImage = msg_send![app, applicationIconImage];
    let icon = icon
        .as_ref()
        .expect("AppKit did not return an application icon");
    let bounds = NSRect::new(NSPoint::new(0., 0.), NSSize::new(SIZE as f64, SIZE as f64));
    let mut proposed = bounds;
    let image = icon
        .CGImageForProposedRect_context_hints(&mut proposed, None, None)
        .expect("AppKit did not render the application icon");
    let color_space = CGColorSpace::with_name(Some(kCGColorSpaceSRGB)).expect("create sRGB space");
    let mut pixels = vec![0_u8; SIZE * SIZE * 4];
    let context = CGBitmapContextCreate(
        pixels.as_mut_ptr().cast(),
        SIZE,
        SIZE,
        8,
        SIZE * 4,
        Some(&color_space),
        CGImageAlphaInfo::PremultipliedLast.0 | CGImageByteOrderInfo::Order32Big.0,
    )
    .expect("create application icon pixel buffer");
    CGContext::draw_image(Some(&context), bounds, Some(&image));
    CGContext::flush(Some(&context));
    drop(context);
    assert!(pixels.chunks_exact(4).any(|pixel| pixel[3] != 0));
    pixels
}

unsafe fn app_icon_probe() {
    use std::{ffi::CString, io::Write};
    // Opaque 2x2 RGBA PNG with a saturated color distinct from either startup icon.
    const TEST_ICON: &[u8] = &[
        0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00, 0x00, 0x00, 0x0d, 0x49, 0x48, 0x44,
        0x52, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x02, 0x08, 0x06, 0x00, 0x00, 0x00, 0x72,
        0xb6, 0x0d, 0x24, 0x00, 0x00, 0x00, 0x1d, 0x49, 0x44, 0x41, 0x54, 0x78, 0x01, 0x01, 0x12,
        0x00, 0xed, 0xff, 0x00, 0xee, 0x00, 0xae, 0xff, 0xee, 0x00, 0xae, 0xff, 0x00, 0xee, 0x00,
        0xae, 0xff, 0xee, 0x00, 0xae, 0xff, 0x5c, 0x1c, 0x0a, 0x6d, 0x3b, 0x47, 0x7a, 0xc3, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4e, 0x44, 0xae, 0x42, 0x60, 0x82,
    ];
    let initial = app_icon_pixels();
    let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
        .parent()
        .unwrap();
    let artifacts = root.join("artifacts");
    std::fs::create_dir_all(&artifacts).expect("create icon fixture directory");
    let path = artifacts.join(format!("macos-app-icon-probe-{}.png", std::process::id()));
    let mut file = std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&path)
        .expect("create private icon fixture");
    file.write_all(TEST_ICON)
        .expect("write private icon fixture");
    drop(file);
    let path_bytes = CString::new(path.to_str().expect("UTF-8 fixture path")).unwrap();
    let missing_path = path.with_extension("missing.png");
    let missing = CString::new(missing_path.to_str().expect("UTF-8 fixture path")).unwrap();
    assert_eq!(app_icon::sp_runtime_app_icon_file(path_bytes.as_ptr()), 1);
    pump(0.1);
    let replacement = app_icon_pixels();
    assert!(
        replacement != initial,
        "application icon image did not change"
    );
    assert_eq!(app_icon::sp_runtime_app_icon_file(missing.as_ptr()), 0);
    assert!(
        app_icon_pixels() == replacement,
        "failed load changed the current icon"
    );
    assert_eq!(app_icon::sp_runtime_app_icon_file(ptr::null()), 1);
    pump(0.1);
    assert!(
        app_icon_pixels() == initial,
        "AppKit default application icon was not restored"
    );

    let startup_path = root.join("src/Sharpite.Build/sharpite.png");
    let startup_file =
        CString::new(startup_path.to_str().expect("UTF-8 startup icon path")).unwrap();
    assert_eq!(super::app::sp_app_icon_file(startup_file.as_ptr()), 1);
    pump(0.1);
    let startup = app_icon_pixels();
    assert!(
        startup != initial && startup != replacement,
        "explicit startup icon was not installed"
    );
    assert_eq!(app_icon::sp_runtime_app_icon_file(path_bytes.as_ptr()), 1);
    pump(0.1);
    assert!(
        app_icon_pixels() == replacement,
        "explicit startup icon was not replaced"
    );
    assert_eq!(app_icon::sp_runtime_app_icon_file(ptr::null()), 1);
    pump(0.1);
    assert!(
        app_icon_pixels() == startup,
        "explicit startup application icon was not restored"
    );
    std::fs::remove_file(path).expect("remove private icon fixture");
    println!("PASS: macOS application icon replacement, failure retention and pixel restore of default and explicit startup icons");
}

unsafe fn first_mouse_event(window: *mut AnyObject) -> *mut AnyObject {
    let number: isize = msg_send![window, windowNumber];
    let event: *mut AnyObject = msg_send![class!(NSEvent),
        mouseEventWithType: 1usize,
        location: NSPoint::new(1.0, 1.0),
        modifierFlags: 0usize,
        timestamp: 0.0f64,
        windowNumber: number,
        context: ptr::null_mut::<AnyObject>(),
        eventNumber: 1isize,
        clickCount: 1isize,
        pressure: 1.0f32
    ];
    assert!(!event.is_null(), "could not construct mouse event");
    event
}
extern "C" {
    fn sp_init(events: sp_event_fn, assets: sp_asset_fn, uploads: sp_upload_fn) -> i32;
    fn sp_mac_auth_status(credentials: i32, touch_id: *mut i32) -> i32;
    fn sp_mac_auth_start(
        credentials: i32,
        reason: *const c_char,
        cancel_title: *const c_char,
    ) -> *mut c_void;
    fn sp_clipboard_write_image(width: i32, height: i32, data: *const u8, length: i32) -> i32;
    fn sp_clipboard_read_image(ctx: *mut c_void, reply: sp_clipboard_image_reply_fn);
}
#[derive(Default)]
struct ImageReply {
    calls: usize,
    status: i32,
    width: i32,
    height: i32,
    pixels: Vec<u8>,
}
unsafe extern "C" fn image_reply(
    ctx: *mut c_void,
    status: i32,
    width: i32,
    height: i32,
    data: *const u8,
    length: i32,
) {
    let reply = &mut *ctx.cast::<ImageReply>();
    reply.calls += 1;
    reply.status = status;
    reply.width = width;
    reply.height = height;
    if !data.is_null() && (0..=1024).contains(&length) {
        reply.pixels = std::slice::from_raw_parts(data, length as usize).to_vec();
    }
}

unsafe fn clipboard_image_probe() {
    // The adapter uses the global pasteboard. Require both the caller's
    // deliberate opt-in and GitHub's disposable hosted-runner markers before
    // even inspecting it. Never run this portion on ordinary local machines.
    if std::env::var("SHARPITE_CI_CLIPBOARD_PROBE").as_deref() != Ok("1") {
        println!("SKIP: macOS clipboard image probe (explicit CI opt-in absent)");
        return;
    }
    assert_eq!(std::env::var("GITHUB_ACTIONS").as_deref(), Ok("true"));
    assert_eq!(std::env::var("CI").as_deref(), Ok("true"));
    assert_eq!(
        std::env::var("RUNNER_ENVIRONMENT").as_deref(),
        Ok("github-hosted")
    );
    assert_eq!(std::env::var("RUNNER_OS").as_deref(), Ok("macOS"));

    let board: *mut AnyObject = msg_send![class!(NSPasteboard), generalPasteboard];
    assert!(!board.is_null(), "general pasteboard unavailable");
    let before: isize = msg_send![board, changeCount];
    let pixels: [u8; 16] = [
        255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255,
    ];
    assert_eq!(sp_clipboard_write_image(2, 2, ptr::null(), 16), 0);
    assert_eq!(sp_clipboard_write_image(0, 2, pixels.as_ptr(), 16), 0);
    assert_eq!(sp_clipboard_write_image(2, 2, pixels.as_ptr(), 15), 0);
    assert_eq!(
        sp_clipboard_write_image(i32::MAX, 2, pixels.as_ptr(), 16),
        0
    );
    let after_invalid: isize = msg_send![board, changeCount];
    assert_eq!(before, after_invalid, "invalid image changed the clipboard");
    assert_eq!(sp_clipboard_write_image(2, 2, pixels.as_ptr(), 16), 1);

    // Read the published native representations and inspect their pixel
    // metadata independently of the adapter's RGBA decoding.
    for (name, required) in [("public.png", true), ("public.tiff", false)] {
        let kind = NSString::from_str(name);
        let data: *mut AnyObject = msg_send![board, dataForType: &*kind];
        if data.is_null() {
            assert!(!required, "clipboard did not publish {name}");
            continue;
        }
        let bytes: usize = msg_send![data, length];
        assert!(bytes > 0, "empty clipboard representation {name}");
        let image: *mut AnyObject = msg_send![class!(NSBitmapImageRep), imageRepWithData: data];
        assert!(
            !image.is_null(),
            "cannot decode native representation {name}"
        );
        let width: isize = msg_send![image, pixelsWide];
        let height: isize = msg_send![image, pixelsHigh];
        let bits: isize = msg_send![image, bitsPerSample];
        let samples: isize = msg_send![image, samplesPerPixel];
        let stride: isize = msg_send![image, bytesPerRow];
        let format: usize = msg_send![image, bitmapFormat];
        assert_eq!(
            (width, height, bits),
            (2, 2, 8),
            "invalid {name} dimensions or depth"
        );
        assert!(
            (3..=4).contains(&samples) && stride >= width * samples,
            "invalid {name} pixel layout"
        );
        println!("Clipboard native {name}: {width}x{height}, {bits}-bit, {samples} samples, stride {stride}, format {format:#x}");
    }
    let mut reply = ImageReply::default();
    sp_clipboard_read_image((&mut reply as *mut ImageReply).cast(), Some(image_reply));
    assert_eq!(
        (reply.calls, reply.status, reply.width, reply.height),
        (1, 1, 2, 2)
    );
    assert_eq!(
        reply.pixels, pixels,
        "clipboard RGBA pixels or row order changed"
    );
    println!("PASS: macOS clipboard image metadata and exact RGBA round trip");
}
unsafe extern "C" fn event(id: i32, kind: i32, value: *const c_char, _: *const c_char) -> i32 {
    delegate::file_drag_probe_event(id, kind, value);
    if id == 703 && kind == SP_PERMISSION {
        return 1;
    }
    if id == 701 && kind == SP_WINDOW_CHANGED {
        CHANGES.fetch_add(1, Ordering::Relaxed);
    }
    0
}
unsafe extern "C" fn asset(
    _: i32,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    ctx: *mut c_void,
    reply: sp_asset_reply_fn,
) {
    if let Some(reply) = reply {
        reply(
            ctx,
            404,
            ptr::null(),
            ptr::null(),
            ptr::null(),
            0,
            ptr::null(),
        );
    }
}
unsafe extern "C" fn upload(_: i32, _: *const c_char, _: *mut c_void, _: sp_read_body_fn) -> i32 {
    0
}
pub(super) unsafe fn pump(seconds: f64) {
    let loop_: *mut AnyObject = msg_send![class!(NSRunLoop), currentRunLoop];
    let until: *mut AnyObject = msg_send![class!(NSDate),dateWithTimeIntervalSinceNow:seconds];
    let _: () = msg_send![loop_,runUntilDate:until];
}
unsafe fn visible(window: *mut AnyObject) -> bool {
    let result: Bool = msg_send![window, isVisible];
    result.as_bool()
}
unsafe fn wait_for_animation(window: *mut AnyObject, expected: bool) {
    // Keep serving AppKit until the completion handler has reported the change.
    // Animation duration alone doesn't bound delivery on a loaded desktop.
    let deadline = Instant::now() + Duration::from_secs(3);
    while CHANGES.load(Ordering::Relaxed) == 0 || visible(window) != expected {
        assert!(
            Instant::now() < deadline,
            "notch animation did not settle (visible = {expected})"
        );
        pump(0.01);
    }
}
unsafe fn create(id: i32, width: i32, height: i32, borderless: i32) {
    assert_eq!(
        webview::sp_create_window(
            id,
            c"Native probe".as_ptr(),
            width,
            height,
            c"about:blank".as_ptr(),
            ptr::null(),
            1,
            borderless,
            c"".as_ptr(),
            0
        ),
        1
    );
}
unsafe fn probe_all_workspaces(id: i32, win: *mut AnyObject) {
    let apply = |value| window::sp_extra(id, SP_VISIBLE_ON_ALL_WORKSPACES, value, ptr::null());
    let read = || -> NSWindowCollectionBehavior { msg_send![win, collectionBehavior] };
    let original = read();
    let baseline = (original
        - (NSWindowCollectionBehavior::CanJoinAllSpaces
            | NSWindowCollectionBehavior::MoveToActiveSpace
            | NSWindowCollectionBehavior::ParticipatesInCycle))
        | NSWindowCollectionBehavior::IgnoresCycle;
    let _: () = msg_send![win, setCollectionBehavior: baseline];
    assert_eq!(apply(1), 1);
    assert_eq!(
        read(),
        baseline | NSWindowCollectionBehavior::CanJoinAllSpaces
    );
    assert_eq!(apply(2), 0);
    assert_eq!(
        read(),
        baseline | NSWindowCollectionBehavior::CanJoinAllSpaces
    );
    assert_eq!(apply(0), 1);
    assert_eq!(read(), baseline);

    let move_to_active = baseline | NSWindowCollectionBehavior::MoveToActiveSpace;
    let _: () = msg_send![win, setCollectionBehavior: move_to_active];
    assert_eq!(apply(1), 0);
    assert_eq!(read(), move_to_active);
    assert_eq!(apply(0), 1);
    assert_eq!(read(), move_to_active);
    let _: () = msg_send![win, setCollectionBehavior: original];
    println!("PASS: macOS all-workspaces visibility preserves other collection behaviors");
}
unsafe fn initialize() {
    let main: Bool = msg_send![class!(NSThread), isMainThread];
    assert!(main.as_bool());
    let _: *mut AnyObject = msg_send![class!(NSApplication), sharedApplication];
    assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
}

pub(super) unsafe fn run_scoped(scope: &str) {
    let startup_policy = match scope {
        "macos-activation-policy" => Some(1),
        "macos-activation-policy-prohibited" => Some(2),
        _ => None,
    };
    if let Some(policy) = startup_policy {
        assert_eq!(
            super::app::sp_mac_init_with_activation_policy(Some(event), Some(asset), Some(upload), policy),
            1
        );
        super::activation_policy::probe(super::activation_policy::from_raw(policy).unwrap());
        return;
    }
    initialize();
    match scope {
        "macos-input" => super::input_enabled::probe(),
        "macos-window-shadow" => super::window_shadow::probe(),
        "macos-window-level" => super::window_order::levels_probe(),
        "macos-window-effective-theme" => super::appearance::probe(),
        "macos-traffic-lights" => super::title_bar::traffic_lights_probe(),
        "macos-simple-fullscreen" => super::simple_fullscreen::probe(),
        "macos-fullscreen-escape" => super::fullscreen_escape::run_probe(),
        "macos-cursor-position" => super::cursor::probe(),
        "macos-cursor-appearance" => super::cursor_appearance::probe(),
        "macos-cursor-grab-lifecycle" => super::cursor_grab::probe(),
        "macos-about-metadata" => super::services::about_probe(),
        "macos-message-buttons" => super::services::message_buttons_probe(),
        "macos-magnification" => super::magnification::probe(),
        "macos-minimum-font-size" => super::minimum_font_size::probe(),
        "macos-webview-print" => super::printing::probe(),
        "macos-swipe-navigation" => super::swipe_navigation::probe(),
        "macos-transient-hide" => super::transient_hide::probe(),
        "macos-file-drag" => delegate::file_drag_probe(),
        _ => panic!("Unknown macOS probe: {scope}"),
    }
}

pub(super) unsafe fn run() {
    initialize();
    super::services::tray_activation_probe();
    super::caption::probe();
    super::window_order::probe();
    super::services::message_severity_probe();
    delegate::file_drag_probe();
    clipboard_image_probe();
    for credentials in 0..=1 {
        let mut touch = -1;
        let status = sp_mac_auth_status(credentials, &mut touch);
        assert!((0..=4).contains(&status));
        assert!((0..=1).contains(&touch));
    }
    assert!(sp_mac_auth_start(0, c"".as_ptr(), ptr::null()).is_null());
    assert_eq!(notch::sp_notch_prepare(0, 660, 92, 0, 0, 0.42), 0);
    assert_eq!(notch::sp_notch_prepare(701, 0, 92, 0, 0, 0.42), 0);
    assert_eq!(notch::sp_notch_prepare(701, 660, 92, 0, 1, 0.0), 0);
    assert_eq!(notch::sp_notch_prepare(701, 660, 92, u32::MAX, 1, 0.02), 1);
    assert_eq!(notch::sp_notch_prepare(701, 660, 92, 0, 1, 0.02), 0);
    assert!(notch::prepared(701));
    create(701, 720, 104, 1);
    assert!(!notch::prepared(701));
    let owner = entry(701).expect("notch window");
    assert!(owner.notch);
    let style: usize = msg_send![owner.window, styleMask];
    assert_ne!(style & (1 << 7), 0);
    let movable: Bool = msg_send![owner.window, isMovable];
    let shadow: Bool = msg_send![owner.window, hasShadow];
    assert!(!movable.as_bool() && !shadow.as_bool());
    let frame: NSRect = msg_send![owner.view, frame];
    assert_eq!(
        (
            frame.origin.x,
            frame.origin.y,
            frame.size.width,
            frame.size.height
        ),
        (30.0, 12.0, 660.0, 92.0)
    );
    let root: *mut AnyObject = msg_send![owner.window, contentView];
    let parent: *mut AnyObject = msg_send![owner.view, superview];
    assert_eq!(parent, root);
    assert_eq!(window::sp_control(701, SP_SIZE, 300, 200, c"".as_ptr()), 0);
    assert_eq!(window::sp_control(701, SP_POSITION, 0, 0, c"".as_ptr()), 0);
    assert_eq!(window::sp_set_size_constraints(701, 10, 10, 20, 20), 0);
    assert_eq!(window::sp_extra(701, SP_BACKDROP, 1, c"7".as_ptr()), 0);
    assert_eq!(
        window::sp_extra(701, SP_VISIBLE_ON_ALL_WORKSPACES, 0, ptr::null()),
        0
    );
    assert_eq!(notch::sp_notch_show(701), 1);
    assert!(visible(owner.window));
    assert_eq!(notch::sp_notch_hide(701), 1);
    CHANGES.store(0, Ordering::Relaxed);
    assert_eq!(notch::sp_notch_show(701), 1);
    wait_for_animation(owner.window, true);
    // A superseded hide completion must never close the panel after the show.
    pump(0.15);
    assert!(visible(owner.window));
    CHANGES.store(0, Ordering::Relaxed);
    assert_eq!(notch::sp_notch_hide(701), 1);
    wait_for_animation(owner.window, false);
    webview::sp_close(701);
    assert!(entry(701).is_none());
    assert_eq!(notch::sp_notch_show(701), 0);
    assert_eq!(notch::sp_notch_hide(701), 0);
    drop(owner);
    assert_eq!(notch::sp_notch_prepare(702, 300, 80, 0, 0, 0.42), 1);
    notch::sp_notch_cancel(702);
    assert!(!notch::prepared(702));
    create(1, 480, 300, 0);
    app_icon_probe();
    let owner = entry(1).expect("window");
    let win = owner.window;
    let view = owner.view;
    probe_all_workspaces(1, win);
    let normal_ui: *mut AnyObject = msg_send![view, UIDelegate];
    assert!(normal_ui.is_null());
    create(703, 240, 160, 0);
    let permission_window = entry(703).expect("permission window");
    assert_eq!(
        inactive_scheduling::sp_mac_inactive_scheduling_prepare(0, 0),
        0
    );
    assert_eq!(
        inactive_scheduling::sp_mac_inactive_scheduling_prepare(706, -1),
        0
    );
    assert_eq!(
        inactive_scheduling::sp_mac_inactive_scheduling_prepare(706, 3),
        0
    );
    assert_eq!(
        inactive_scheduling::sp_mac_inactive_scheduling_prepare(703, 0),
        0
    );
    let process: *mut AnyObject = msg_send![class!(NSProcessInfo), processInfo];
    let scheduling_supported: Bool = msg_send![process, isOperatingSystemAtLeastVersion: objc2_foundation::NSOperatingSystemVersion { majorVersion: 14, minorVersion: 0, patchVersion: 0 }];
    let scheduling_prepared = inactive_scheduling::sp_mac_inactive_scheduling_prepare(706, 0);
    if scheduling_supported.as_bool() {
        assert_eq!(scheduling_prepared, 1);
        assert_eq!(
            inactive_scheduling::sp_mac_inactive_scheduling_prepare(706, 1),
            0
        );
        let peer_config: *mut AnyObject = msg_send![permission_window.view, configuration];
        let peer_preferences: *mut AnyObject = msg_send![peer_config, preferences];
        let peer_before: isize = msg_send![peer_preferences, inactiveSchedulingPolicy];
        for (id, policy) in [(706, 0), (707, 1), (708, 2)] {
            if id != 706 {
                assert_eq!(
                    inactive_scheduling::sp_mac_inactive_scheduling_prepare(id, policy),
                    1
                );
            }
            create(id, 240, 160, 0);
            inactive_scheduling::sp_mac_inactive_scheduling_cancel(id);
            assert!(inactive_scheduling::requested(id).is_none());
            let configured = entry(id).expect("inactive scheduling window");
            let config: *mut AnyObject = msg_send![configured.view, configuration];
            let preferences: *mut AnyObject = msg_send![config, preferences];
            let actual: isize = msg_send![preferences, inactiveSchedulingPolicy];
            let peer_after: isize = msg_send![peer_preferences, inactiveSchedulingPolicy];
            assert_eq!(actual, policy as isize);
            assert_eq!(peer_after, peer_before);
            webview::sp_close(id);
        }
        println!("PASS: macOS inactive scheduling policies are per window; timing not asserted");
    } else {
        assert_eq!(scheduling_prepared, 0);
        println!("SKIP: macOS inactive scheduling requires macOS 14 or later");
    }
    let response_selector = sel!(webView:decidePolicyForNavigationResponse:decisionHandler:);
    let action_download_selector = sel!(webView:navigationAction:didBecomeDownload:);
    let ordinary_response: Bool =
        msg_send![permission_window.delegate, respondsToSelector: response_selector];
    let ordinary_download: Bool =
        msg_send![permission_window.delegate, respondsToSelector: action_download_selector];
    assert!(!ordinary_response.as_bool() && !ordinary_download.as_bool());
    assert_eq!(download_policy::sp_mac_block_downloads_prepare(0), 0);
    assert_eq!(download_policy::sp_mac_block_downloads_prepare(703), 0);
    if download_policy::sp_mac_block_downloads_prepare(705) == 1 {
        download_policy::probe_decisions();
        assert_eq!(download_policy::sp_mac_block_downloads_prepare(705), 0);
        create(705, 240, 160, 0);
        download_policy::sp_mac_block_downloads_cancel(705);
        assert!(!download_policy::prepared(705));
        let blocked = entry(705).expect("download-blocked window");
        assert!(blocked.block_downloads && !permission_window.block_downloads);
        let blocked_response: Bool =
            msg_send![blocked.delegate, respondsToSelector: response_selector];
        let blocked_download: Bool =
            msg_send![blocked.delegate, respondsToSelector: action_download_selector];
        assert!(blocked_response.as_bool() && blocked_download.as_bool());
        webview::sp_close(705);
        drop(blocked);
        println!("PASS: macOS download policy is isolated to the opted-in delegate");
    } else {
        println!("SKIP: macOS download policy requires WebKit 11.3 or later");
    }
    let default_preview: Bool = msg_send![permission_window.view, allowsLinkPreview];
    assert!(default_preview.as_bool());
    assert_eq!(link_preview::sp_mac_link_preview_prepare(0), 0);
    assert_eq!(link_preview::sp_mac_link_preview_prepare(703), 0);
    assert_eq!(link_preview::sp_mac_link_preview_prepare(704), 1);
    assert_eq!(link_preview::sp_mac_link_preview_prepare(704), 0);
    assert_eq!(first_mouse::sp_mac_first_mouse_prepare(0), 0);
    assert_eq!(first_mouse::sp_mac_first_mouse_prepare(703), 0);
    assert_eq!(first_mouse::sp_mac_first_mouse_prepare(704), 1);
    assert_eq!(first_mouse::sp_mac_first_mouse_prepare(704), 0);
    create(704, 240, 160, 0);
    link_preview::sp_mac_link_preview_cancel(704);
    first_mouse::sp_mac_first_mouse_cancel(704);
    assert!(!link_preview::disabled(704));
    assert!(!first_mouse::enabled(704));
    let preview_window = entry(704).expect("link preview window");
    let allowed: Bool = msg_send![preview_window.view, allowsLinkPreview];
    let peer_allowed: Bool = msg_send![permission_window.view, allowsLinkPreview];
    assert!(!allowed.as_bool() && peer_allowed.as_bool());
    let peer = permission_window.view;
    let peer_event = first_mouse_event(permission_window.window);
    let opted_in_event = first_mouse_event(preview_window.window);
    let expected: Bool = msg_send![super(peer,class!(WKWebView)),acceptsFirstMouse:peer_event];
    let default_first: Bool = msg_send![peer,acceptsFirstMouse:peer_event];
    let accepted: Bool = msg_send![preview_window.view,acceptsFirstMouse:opted_in_event];
    assert_eq!(default_first.as_bool(), expected.as_bool());
    assert!(accepted.as_bool());
    println!("PASS: macOS first-mouse selector preserves default and enables one window");
    webview::sp_close(704);
    drop(preview_window);
    println!("PASS: macOS link preview policy is per window");
    assert_eq!(content_protection::sp_mac_content_protection_get(-1), -1);
    assert_eq!(content_protection::sp_mac_content_protection_set(-1, 1), 0);
    assert_eq!(content_protection::sp_mac_content_protection_get(1), 0);
    assert_eq!(content_protection::sp_mac_content_protection_get(703), 0);
    assert_eq!(content_protection::sp_mac_content_protection_set(1, 2), 0);
    assert_eq!(content_protection::sp_mac_content_protection_set(1, 1), 1);
    assert_eq!(content_protection::sp_mac_content_protection_get(1), 1);
    assert_eq!(content_protection::sp_mac_content_protection_get(703), 0);
    assert_eq!(content_protection::sp_mac_content_protection_set(1, 0), 1);
    assert_eq!(content_protection::sp_mac_content_protection_get(1), 0);
    println!("PASS: macOS legacy window sharing policy; capture behavior not asserted");
    let set_background = window_background::sp_window_set_background_color;
    let peer_color: *mut AnyObject = msg_send![permission_window.window, backgroundColor];
    assert_eq!(set_background(-1, 0, 0, 0, 255), 0);
    assert_eq!(set_background(1, 31, 77, 149, 255), 1);
    assert_eq!(set_background(1, 180, 90, 45, 128), 1);
    let color: *mut AnyObject = msg_send![win, backgroundColor];
    let alpha: f64 = msg_send![color, alphaComponent];
    assert!((alpha - 128.0 / 255.0).abs() < 0.00001);
    let unchanged: *mut AnyObject = msg_send![permission_window.window, backgroundColor];
    let peer_unaffected: Bool = msg_send![unchanged, isEqual: peer_color];
    assert!(peer_unaffected.as_bool());
    assert_eq!(set_background(1, 0, 0, 0, 0), 1);
    println!("PASS: macOS AppKit window background supports RGBA and is per window");
    let permission_ui: *mut AnyObject = msg_send![permission_window.view, UIDelegate];
    let process: *mut AnyObject = msg_send![class!(NSProcessInfo), processInfo];
    let inspectable: Bool = msg_send![process, isOperatingSystemAtLeastVersion:
        objc2_foundation::NSOperatingSystemVersion { majorVersion: 13, minorVersion: 3, patchVersion: 0 }];
    assert_eq!(web_inspector::sp_mac_web_inspector_get(-1), -1);
    if inspectable.as_bool() {
        let original = web_inspector::sp_mac_web_inspector_get(1);
        let peer = web_inspector::sp_mac_web_inspector_get(703);
        assert!(matches!(original, 0 | 1) && matches!(peer, 0 | 1));
        assert_eq!(web_inspector::sp_mac_web_inspector_set(1, 2), 0);
        for enabled in [1, 0, original] {
            assert_eq!(web_inspector::sp_mac_web_inspector_set(1, enabled), 1);
            assert_eq!(web_inspector::sp_mac_web_inspector_get(1), enabled);
            assert_eq!(web_inspector::sp_mac_web_inspector_get(703), peer);
        }
        println!("PASS: macOS Safari Web Inspector setting applies per window");
    } else {
        assert_eq!(web_inspector::sp_mac_web_inspector_get(1), -1);
        assert_eq!(web_inspector::sp_mac_web_inspector_set(1, 1), 0);
    }
    let supported: Bool = msg_send![process, isOperatingSystemAtLeastVersion: objc2_foundation::NSOperatingSystemVersion { majorVersion: 12, minorVersion: 0, patchVersion: 0 }];
    if supported.as_bool() {
        assert_eq!(permission_ui, permission_window.delegate);
        delegate::probe_media(&permission_window);
    } else {
        assert!(permission_ui.is_null());
    }
    webview::sp_close(703);
    drop(permission_window);
    let key: Bool = msg_send![win, canBecomeKeyWindow];
    assert_eq!(fullscreen_target::sp_window_fullscreen_on_monitor(-1, 0, 0), 0);
    owner.fullscreen_transition.set(true);
    assert_eq!(fullscreen_target::sp_window_fullscreen_on_monitor(1, 0, 0), 0);
    assert_eq!(window::sp_control(1, SP_FULLSCREEN, 1, 0, c"".as_ptr()), 1);
    assert_eq!(owner.fullscreen_pending.get(), Some(true));
    assert_eq!(window::sp_control(1, SP_FULLSCREEN, 0, 0, c"".as_ptr()), 1);
    assert_eq!(owner.fullscreen_pending.get(), Some(false));
    let _: () = msg_send![owner.delegate, windowDidFailToEnterFullScreen: win];
    assert!(owner.fullscreen_pending.get().is_none());
    assert!(!owner.fullscreen_transition.get());
    let before: NSRect = msg_send![win, frame];
    owner.fullscreen_original_origin.set(Some(before.origin));
    let moved = NSPoint::new(before.origin.x + 10.0, before.origin.y + 10.0);
    let _: () = msg_send![win, setFrameOrigin: moved];
    owner.fullscreen_transition.set(true);
    let _: () = msg_send![owner.delegate, windowDidFailToEnterFullScreen: win];
    let after: NSRect = msg_send![win, frame];
    assert_eq!(after.origin, before.origin);
    assert!(owner.fullscreen_original_origin.get().is_none());
    assert!(!owner.fullscreen_transition.get());
    owner.fullscreen_request.set(Some(42));
    let _: () = msg_send![owner.delegate, windowWillEnterFullScreen: ptr::null::<AnyObject>()];
    fullscreen_target::expire_request(1, 42);
    assert!(owner.fullscreen_transition.get());
    let _: () = msg_send![owner.delegate, windowDidFailToEnterFullScreen: win];
    assert!(!owner.fullscreen_transition.get());
    owner.fullscreen_original_origin.set(Some(before.origin));
    let _: () = msg_send![win, setFrameOrigin: moved];
    owner.fullscreen_request.set(Some(41));
    owner.fullscreen_transition.set(true);
    fullscreen_target::expire_request(1, 40);
    assert_eq!(owner.fullscreen_request.get(), Some(41));
    assert!(owner.fullscreen_transition.get());
    fullscreen_target::expire_request(1, 41);
    let after: NSRect = msg_send![win, frame];
    assert_eq!(after.origin, before.origin);
    assert!(owner.fullscreen_request.get().is_none());
    assert!(owner.fullscreen_original_origin.get().is_none());
    assert!(!owner.fullscreen_transition.get());
    owner.fullscreen_original_origin.set(Some(before.origin));
    let _: () = msg_send![win, setFrameOrigin: moved];
    owner.fullscreen_transition.set(true);
    let _: () = msg_send![owner.delegate, windowDidExitFullScreen: ptr::null::<AnyObject>()];
    let after: NSRect = msg_send![win, frame];
    assert_eq!(after.origin, before.origin);
    assert!(owner.fullscreen_original_origin.get().is_none());
    assert!(!owner.fullscreen_transition.get());
    let main: Bool = msg_send![win, canBecomeMainWindow];
    assert!(key.as_bool() && main.as_bool());
    assert_eq!(window::sp_extra(1, SP_FOCUSABLE, 0, c"".as_ptr()), 1);
    let key: Bool = msg_send![win, canBecomeKeyWindow];
    let main: Bool = msg_send![win, canBecomeMainWindow];
    assert!(!key.as_bool() && !main.as_bool());
    assert_eq!(window::sp_extra(1, SP_FOCUSABLE, 2, c"".as_ptr()), 0);
    let key: Bool = msg_send![win, canBecomeKeyWindow];
    let main: Bool = msg_send![win, canBecomeMainWindow];
    assert!(!key.as_bool() && !main.as_bool());
    assert_eq!(window::sp_extra(1, SP_FOCUSABLE, 1, c"".as_ptr()), 1);
    let key: Bool = msg_send![win, canBecomeKeyWindow];
    let main: Bool = msg_send![win, canBecomeMainWindow];
    assert!(key.as_bool() && main.as_bool());
    assert_eq!(
        window::sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 1, c"".as_ptr()),
        1
    );
    let ignores: Bool = msg_send![win, ignoresMouseEvents];
    assert!(ignores.as_bool());
    assert_eq!(
        window::sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 2, c"".as_ptr()),
        0
    );
    let ignores: Bool = msg_send![win, ignoresMouseEvents];
    assert!(ignores.as_bool());
    assert_eq!(
        window::sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 0, c"".as_ptr()),
        1
    );
    let ignores: Bool = msg_send![win, ignoresMouseEvents];
    assert!(!ignores.as_bool());

    create(2, 240, 160, 0);
    let child = entry(2).expect("owned window");
    let initial: *mut AnyObject = msg_send![child.window, parentWindow];
    assert!(initial.is_null());
    assert_eq!(window::sp_extra(2, SP_OWNER, 1, c"".as_ptr()), 1);
    let actual: *mut AnyObject = msg_send![child.window, parentWindow];
    assert_eq!(actual, win);
    assert_eq!(window::sp_extra(2, SP_OWNER, 2, c"".as_ptr()), 0);
    assert_eq!(window::sp_extra(2, SP_OWNER, i32::MAX, c"".as_ptr()), 0);
    let actual: *mut AnyObject = msg_send![child.window, parentWindow];
    assert_eq!(actual, win);
    assert_eq!(window::sp_extra(2, SP_OWNER, 0, c"".as_ptr()), 1);
    let detached: *mut AnyObject = msg_send![child.window, parentWindow];
    assert!(detached.is_null());
    webview::sp_close(2);
    assert!(entry(2).is_none());
    drop(child);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 1, c"7".as_ptr()), 1);
    let backdrop = owner.backdrop.get();
    assert!(!backdrop.is_null());
    let material: isize = msg_send![backdrop, material];
    assert_eq!(material, 7);
    let blending: isize = msg_send![backdrop, blendingMode];
    assert_eq!(blending, 0);
    let root: *mut AnyObject = msg_send![win, contentView];
    let view_parent: *mut AnyObject = msg_send![view, superview];
    let back_parent: *mut AnyObject = msg_send![backdrop, superview];
    assert_eq!(view_parent, root);
    assert_eq!(back_parent, root);
    let _: () = msg_send![win,setContentSize:NSSize::new(640.0,420.0)];
    let _: () = msg_send![root, layoutSubtreeIfNeeded];
    let bounds: NSRect = msg_send![root, bounds];
    let vf: NSRect = msg_send![view, frame];
    let bf: NSRect = msg_send![backdrop, frame];
    assert_eq!(vf, bounds);
    assert_eq!(bf, bounds);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 1, c"8".as_ptr()), 0);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 1, c"12".as_ptr()), 1);
    let material: isize = msg_send![backdrop, material];
    assert_eq!(material, 12);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 0, c"".as_ptr()), 1);
    assert!(owner.backdrop.get().is_null());
    let content: *mut AnyObject = msg_send![win, contentView];
    assert_eq!(content, view);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 1, c"0".as_ptr()), 1);
    assert_eq!(window::sp_extra(1, SP_BACKDROP, 0, c"".as_ptr()), 1);
    webview::sp_close(1);
    assert!(entry(1).is_none());
    drop(owner);
    super::app::sp_quit();
    println!("PASS: macOS production window, notch, backdrop and authentication readiness");
}
