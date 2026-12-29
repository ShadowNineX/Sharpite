//! A borderless AppKit window in its current Space.
use super::{app, emit, entry, is_quitting, owner, window, WindowEntry};
use crate::abi::SP_WINDOW_CHANGED;
use dispatch2::DispatchQueue;
use objc2::{msg_send, runtime::AnyObject, MainThreadMarker};
use objc2_app_kit::{
    NSApplicationPresentationOptions as Presentation, NSWindow,
    NSWindowCollectionBehavior as Space, NSWindowStyleMask as Style,
};
use objc2_foundation::NSRect;
use std::{cell::Cell, ptr::null};

const FRAME_STYLE: Style = Style::Titled
    .union(Style::Closable)
    .union(Style::Miniaturizable)
    .union(Style::Resizable)
    .union(Style::FullSizeContentView);
const SPACE_POLICY: Space = Space::FullScreenPrimary
    .union(Space::FullScreenAuxiliary)
    .union(Space::FullScreenNone);

#[derive(Clone, Copy)]
struct Snapshot {
    frame: NSRect,
    style: Style,
    space_policy: Space,
    movable: bool,
}

#[derive(Default)]
pub(super) struct State {
    saved: Cell<Option<Snapshot>>,
    changing: Cell<bool>,
}

impl State {
    pub(super) fn active(&self) -> bool {
        self.saved.get().is_some()
    }

    pub(super) fn changing(&self) -> bool {
        self.changing.get()
    }

    pub(super) fn defer_resizable(&self, enabled: bool) -> bool {
        let Some(mut saved) = self.saved.get() else {
            return false;
        };
        saved.style.set(Style::Resizable, enabled);
        self.saved.set(Some(saved));
        true
    }
}

thread_local! {
    // AppKit sets presentation options per application. Only a key window in this mode
    // requests presentation, and leaving restores the options that we actually replaced.
    static PRESENTATION: Cell<Option<(Presentation, Presentation)>> = const { Cell::new(None) };
}

unsafe fn native(w: &WindowEntry) -> &NSWindow {
    &*w.window.cast::<NSWindow>()
}

fn live(w: &WindowEntry) -> bool {
    !unsafe { is_quitting() } && entry(w.id).is_some_and(|current| std::ptr::eq(&*current, w))
}

fn presentation_for(current: Presentation) -> Presentation {
    let mut next = current;
    if !next.intersects(Presentation::HideDock | Presentation::AutoHideDock) {
        next.insert(Presentation::AutoHideDock);
    }
    if !next.intersects(Presentation::HideMenuBar | Presentation::AutoHideMenuBar) {
        next.insert(Presentation::AutoHideMenuBar);
    }
    next
}

unsafe fn wants_presentation(key: *mut AnyObject) -> bool {
    !key.is_null()
        && [key, msg_send![key, sheetParent]]
            .into_iter()
            .any(|window| {
                !window.is_null() && owner(window).is_some_and(|w| w.simple_fullscreen.active())
            })
}

fn presentation_update(
    held: &Cell<Option<(Presentation, Presentation)>>,
    current: Presentation,
    active: bool,
) -> Option<Presentation> {
    if active && !current.contains(Presentation::FullScreen) {
        if held.get().is_none() {
            let next = presentation_for(current);
            if next != current {
                held.set(Some((current, next)));
                return Some(next);
            }
        }
    } else if let Some((original, applied)) = held.take() {
        if current == applied {
            return Some(original);
        }
    }
    None
}

pub(super) unsafe fn refresh_presentation() {
    let app = app::application();
    let key: *mut AnyObject = msg_send![app, keyWindow];
    let active = !is_quitting() && wants_presentation(key);
    let current: Presentation = msg_send![app, presentationOptions];
    if let Some(next) = PRESENTATION.with(|held| presentation_update(held, current, active)) {
        let _: () = msg_send![app, setPresentationOptions: next];
    }
}

pub(super) fn key_changed(w: &WindowEntry) {
    if PRESENTATION.get().is_none() && !w.simple_fullscreen.active() {
        return;
    }
    // Resolve the new key window after AppKit has finished switching windows.
    DispatchQueue::main().exec_async(|| unsafe { refresh_presentation() });
}

fn valid_frame(frame: NSRect) -> bool {
    frame.origin.x.is_finite()
        && frame.origin.y.is_finite()
        && frame.size.width.is_finite()
        && frame.size.height.is_finite()
        && frame.size.width > 0.0
        && frame.size.height > 0.0
}

fn same_frame(a: NSRect, b: NSRect) -> bool {
    (a.origin.x - b.origin.x).abs() <= 0.5
        && (a.origin.y - b.origin.y).abs() <= 0.5
        && (a.size.width - b.size.width).abs() <= 0.5
        && (a.size.height - b.size.height).abs() <= 0.5
}

unsafe fn restore(w: &WindowEntry, saved: Snapshot) {
    let window = native(w);
    let collection = window.collectionBehavior();
    window.setCollectionBehavior((collection - SPACE_POLICY) | saved.space_policy);
    if live(w) {
        window.setStyleMask(saved.style);
    }
    if live(w) {
        window.setMovable(saved.movable);
        let frame = window::constrained_frame(w.window, saved.frame);
        window.setFrame_display(frame, window.isVisible());
    }
    if live(w) {
        window::apply_decorations(w.id);
    }
}

unsafe fn enter(w: &WindowEntry, style: Style) -> bool {
    let window = native(w);
    if !window.isVisible()
        || window.isMiniaturized()
        || window.parentWindow().is_some()
        || window.attachedSheet().is_some()
        || window
            .tabGroup()
            .is_some_and(|group| group.windows().count() > 1)
    {
        return false;
    }
    let Some(screen) = window.screen() else {
        return false;
    };
    let frame = window.frame();
    let target = screen.frame();
    if !valid_frame(frame) || !valid_frame(target) {
        return false;
    }
    let collection = window.collectionBehavior();
    let saved = Snapshot {
        frame,
        style,
        space_policy: collection & SPACE_POLICY,
        movable: window.isMovable(),
    };
    w.simple_fullscreen.saved.set(Some(saved));
    window.setCollectionBehavior((collection - SPACE_POLICY) | Space::FullScreenNone);
    if live(w) {
        window.setStyleMask(style - FRAME_STYLE);
    }
    if live(w) {
        window.setMovable(false);
        refresh_presentation();
    }
    if live(w) {
        window.setFrame_display(target, true);
    }
    if !live(w) {
        return false;
    }
    if window
        .styleMask()
        .intersects(FRAME_STYLE | Style::FullScreen)
        || !same_frame(window.frame(), target)
    {
        w.simple_fullscreen.saved.take();
        refresh_presentation();
        restore(w, saved);
        return false;
    }
    true
}

pub(super) unsafe fn apply(w: &WindowEntry, enabled: bool) -> bool {
    let window = native(w);
    let style = window.styleMask();
    if w.notch
        || w.fullscreen_transition.get()
        || style.contains(Style::FullScreen)
        || w.simple_fullscreen.changing()
    {
        return false;
    }
    if enabled == w.simple_fullscreen.active() {
        return true;
    }
    w.simple_fullscreen.changing.set(true);
    let accepted = if enabled {
        enter(w, style)
    } else {
        if let Some(saved) = w.simple_fullscreen.saved.take() {
            refresh_presentation();
            if live(w) {
                restore(w, saved);
            }
        }
        live(w)
    };
    w.simple_fullscreen.changing.set(false);
    if live(w) {
        emit(w.id, SP_WINDOW_CHANGED, null(), null());
    }
    accepted && live(w)
}

pub(super) unsafe fn closed(w: &WindowEntry) {
    if w.simple_fullscreen.saved.take().is_some() {
        refresh_presentation();
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_simple_fullscreen(id: i32, enabled: i32) -> i32 {
    if MainThreadMarker::new().is_none() || is_quitting() || !matches!(enabled, 0 | 1) {
        return 0;
    }
    let Some(w) = entry(id) else { return 0 };
    i32::from(apply(&w, enabled == 1))
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::{fullscreen_target, webview};
    use crate::abi::{sp_window_info, SP_FULLSCREEN, SP_RESIZABLE};
    use objc2::class;
    use std::time::{Duration, Instant};

    const MAIN: i32 = 737;
    const PEER: i32 = 738;
    let create = |id| {
        assert_eq!(
            webview::sp_create_window(
                id,
                c"Simple fullscreen fixture".as_ptr(),
                300,
                180,
                c"about:blank".as_ptr(),
                null(),
                0,
                0,
                c"".as_ptr(),
                0,
            ),
            1
        );
        entry(id).unwrap()
    };
    let app = app::application();
    let presentation = || -> Presentation { msg_send![app, presentationOptions] };
    let until = |phase: &str, condition: &dyn Fn() -> bool| {
        let deadline = Instant::now() + Duration::from_secs(5);
        while !condition() {
            assert!(
                Instant::now() < deadline,
                "AppKit fullscreen fixture did not settle: {phase}"
            );
            let run_loop: *mut AnyObject = msg_send![class!(NSRunLoop), currentRunLoop];
            let date: *mut AnyObject =
                msg_send![class!(NSDate), dateWithTimeIntervalSinceNow: 0.01f64];
            let _: () = msg_send![run_loop, runUntilDate: date];
        }
    };
    let set = sp_window_simple_fullscreen;
    let base = presentation();
    let held = Cell::new(None);
    let apply_presentation =
        |current, key| presentation_update(&held, current, wants_presentation(key));
    // Test which fixture window would own the presentation without waiting for
    // the runner's Window Server to give this process foreground keyboard focus.
    let policy_base = Presentation::Default;
    let expected_presentation = presentation_for(policy_base);
    assert_ne!(expected_presentation, policy_base);
    assert_eq!(set(MAIN, 1), 0);
    let main = create(MAIN);
    let peer = create(PEER);
    let main_window = native(&main);
    let peer_window = native(&peer);
    // The adapter shows ordinary windows during creation.
    webview::sp_hide(MAIN);
    until("hide main window", &|| !main_window.isVisible());
    assert_eq!(set(MAIN, 1), 0, "hidden window accepted simple fullscreen");
    webview::sp_show(MAIN);
    until("show main window", &|| main_window.isVisible());
    main.fullscreen_transition.set(true);
    assert_eq!(set(MAIN, 1), 0);
    main.fullscreen_transition.set(false);
    let main_frame = main_window.frame();
    let main_style = main_window.styleMask();
    let main_collection = main_window.collectionBehavior();
    let main_movable = main_window.isMovable();
    let full_frame = main_window.screen().unwrap().frame();
    assert!(main_window.isOnActiveSpace());
    assert_eq!(set(MAIN, 1), 1);
    assert_eq!(set(MAIN, 1), 1);
    assert!(main_window.isOnActiveSpace());
    assert!(same_frame(main_window.frame(), full_frame));
    assert!(!main_window
        .styleMask()
        .intersects(FRAME_STYLE | Style::FullScreen));
    assert!(wants_presentation(main.window));
    assert!(!wants_presentation(peer.window));
    assert_eq!(
        apply_presentation(policy_base, main.window),
        Some(expected_presentation)
    );
    assert_eq!(apply_presentation(expected_presentation, main.window), None);
    assert_eq!(
        apply_presentation(expected_presentation, peer.window),
        Some(policy_base)
    );
    assert_eq!(
        fullscreen_target::sp_window_fullscreen_on_monitor(MAIN, 0, 0),
        0
    );
    let mut info: sp_window_info = std::mem::zeroed();
    assert_eq!(window::sp_inspect(MAIN, &mut info), 1);
    assert_eq!(info.fullscreen, 2);
    assert_eq!(window::sp_control(MAIN, SP_RESIZABLE, 0, 0, null()), 1);

    assert!(peer_window.isVisible());
    let peer_frame = peer_window.frame();
    assert_eq!(set(PEER, 1), 1);
    assert!(wants_presentation(peer.window));
    assert_eq!(
        apply_presentation(policy_base, peer.window),
        Some(expected_presentation)
    );
    assert_eq!(window::sp_control(MAIN, SP_FULLSCREEN, 0, 0, null()), 1);
    assert!(!main.simple_fullscreen.active());
    assert!(same_frame(main_window.frame(), main_frame));
    assert_eq!(main_window.styleMask(), main_style - Style::Resizable);
    assert_eq!(main_window.collectionBehavior(), main_collection);
    assert_eq!(main_window.isMovable(), main_movable);
    assert!(!same_frame(peer_window.frame(), peer_frame));
    assert!(!wants_presentation(main.window));

    let top = main_frame.origin.y + main_frame.size.height;
    for (min_width, min_height, max_width, max_height, width, height) in
        [(420, 290, 0, 0, 420, 290), (0, 0, 350, 230, 350, 230)]
    {
        assert_eq!(set(MAIN, 1), 1);
        assert_eq!(
            window::sp_set_size_constraints(MAIN, min_width, min_height, max_width, max_height),
            1
        );
        assert!(same_frame(main_window.frame(), full_frame));
        assert_eq!(set(MAIN, 0), 1);
        let frame = main_window.frame();
        let content = main_window.contentRectForFrameRect(frame);
        assert!((content.size.width - f64::from(width)).abs() <= 0.5);
        assert!((content.size.height - f64::from(height)).abs() <= 0.5);
        assert!((frame.origin.x - main_frame.origin.x).abs() <= 0.5);
        assert!((frame.origin.y + frame.size.height - top).abs() <= 0.5);
    }

    assert!(peer.simple_fullscreen.active());
    webview::sp_close(PEER);
    until("close peer window", &|| entry(PEER).is_none());
    assert_eq!(
        apply_presentation(expected_presentation, std::ptr::null_mut()),
        Some(policy_base)
    );
    assert!(held.get().is_none());
    webview::sp_close(MAIN);
    assert!(entry(MAIN).is_none());
    refresh_presentation();
    assert_eq!(presentation(), base);
    println!(
        "PASS: macOS same-Space fullscreen, frame and constraints restore, peer presentation policy and cleanup"
    );
}
