//! Opt-in AppKit drag destination phases, separate from the legacy drop callback.
use super::*;
use objc2::MainThreadMarker;
use objc2_app_kit::NSView;
use objc2_foundation::{NSPoint, NSRect, NSSize};
use std::ffi::CString;
use std::ptr;

const COPY: usize = 1;

#[derive(Default)]
struct Tracking {
    enabled: bool,
    session: Option<Session>,
}

struct Session {
    sequence: isize,
    active: bool,
    position: (f64, f64),
}

thread_local! {
    static TRACKING: RefCell<HashMap<i32, Tracking>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_file_drag_enabled(id: i32, enabled: i32) -> i32 {
    if !matches!(enabled, 0 | 1) || MainThreadMarker::new().is_none() || is_quitting() {
        return 0;
    }
    let Some(w) = entry(id) else {
        return 0;
    };
    if enabled == 1 {
        if !w.accepts_files.get() {
            return 0;
        }
        TRACKING.with_borrow_mut(|tracking| tracking.entry(id).or_default().enabled = true);
    } else {
        disable(&w);
    }
    1
}

pub(super) unsafe fn disable(w: &WindowEntry) {
    let leave = TRACKING.with_borrow_mut(|tracking| {
        let Some(state) = tracking.get_mut(&w.id) else {
            return false;
        };
        state.enabled = false;
        state
            .session
            .as_mut()
            .is_some_and(|session| std::mem::replace(&mut session.active, false))
    });
    if leave && !is_quitting() {
        send(w.id, c"leave", None, None);
    }
}

pub(super) fn closed(id: i32) {
    TRACKING.with_borrow_mut(|tracking| tracking.remove(&id));
}

pub(super) fn enabled(w: &WindowEntry) -> bool {
    w.accepts_files.get()
        && TRACKING.with_borrow(|tracking| tracking.get(&w.id).is_some_and(|state| state.enabled))
}

fn live(w: &WindowEntry) -> bool {
    !unsafe { is_quitting() } && entry(w.id).is_some_and(|current| current.view == w.view)
}

unsafe fn sequence(sender: Obj) -> Option<isize> {
    if sender.is_null() {
        return None;
    }
    Some(msg_send![sender, draggingSequenceNumber])
}

unsafe fn can_copy(sender: Obj) -> bool {
    let operations: usize = msg_send![sender, draggingSourceOperationMask];
    operations & COPY != 0
}

fn content_pixels(point: NSPoint, bounds: NSRect, flipped: bool, scale: NSSize) -> (f64, f64) {
    let x = point.x - bounds.origin.x;
    let y = if flipped {
        point.y - bounds.origin.y
    } else {
        bounds.origin.y + bounds.size.height - point.y
    };
    (x * scale.width, y * scale.height)
}

unsafe fn position(w: &WindowEntry, sender: Obj) -> Option<(f64, f64)> {
    let destination: Obj = msg_send![sender, draggingDestinationWindow];
    if destination != w.window {
        return None;
    }
    let view = &*w.view.cast::<NSView>();
    let location: NSPoint = msg_send![sender, draggingLocation];
    let point = view.convertPoint_fromView(location, None);
    // Measure the offset from the view's visual top left before changing units.
    // The local view's orientation need not describe the backing store's axes.
    let scale = view.convertSizeToBacking(NSSize::new(1.0, 1.0));
    let (x, y) = content_pixels(point, view.bounds(), view.isFlipped(), scale);
    (x.is_finite() && y.is_finite()).then_some((x, y))
}

unsafe fn local_file_path(url: Obj) -> Option<CString> {
    let file: Bool = msg_send![url, isFileURL];
    if !file.as_bool() {
        return None;
    }
    let host: Obj = msg_send![url, host];
    if !host.is_null() {
        let host = text(host);
        if host.is_null() {
            return None;
        }
        let host = CStr::from_ptr(host).to_bytes();
        if !host.is_empty() && !host.eq_ignore_ascii_case(b"localhost") {
            return None;
        }
    }
    let path: Obj = msg_send![url, path];
    let absolute: Bool = msg_send![path, isAbsolutePath];
    let bytes = text(path);
    if !absolute.as_bool() || bytes.is_null() {
        return None;
    }
    let path = CStr::from_ptr(bytes);
    path.to_str().ok()?;
    Some(path.to_owned())
}

unsafe fn paths(sender: Obj) -> Vec<CString> {
    let urls = file_urls(sender);
    let count: usize = msg_send![urls, count];
    (0..count)
        .filter_map(|index| local_file_path(msg_send![urls, objectAtIndex: index]))
        .collect()
}

unsafe fn send(id: i32, phase: &CStr, position: Option<(f64, f64)>, paths: Option<&[CString]>) {
    let payload: Obj = msg_send![class!(NSMutableDictionary), dictionary];
    let phase: Obj = msg_send![class!(NSString), stringWithUTF8String: phase.as_ptr()];
    let _: () = msg_send![payload, setObject: phase, forKey: &*NSString::from_str("phase")];
    if let Some((x, y)) = position {
        for (key, value) in [("x", x), ("y", y)] {
            let number: Obj = msg_send![class!(NSNumber), numberWithDouble: value];
            let _: () = msg_send![payload, setObject: number, forKey: &*NSString::from_str(key)];
        }
    }
    if let Some(paths) = paths {
        let values: Obj = msg_send![class!(NSMutableArray), arrayWithCapacity: paths.len()];
        for path in paths {
            let string: Obj = msg_send![class!(NSString), stringWithUTF8String: path.as_ptr()];
            let _: () = msg_send![values, addObject: string];
        }
        let _: () = msg_send![payload, setObject: values, forKey: &*NSString::from_str("paths")];
    }
    let data: Obj = msg_send![class!(NSJSONSerialization), dataWithJSONObject: payload, options: 0usize,
        error: ptr::null_mut::<Obj>()];
    let bytes: *const u8 = msg_send![data, bytes];
    let len: usize = msg_send![data, length];
    if !bytes.is_null() && len != 0 {
        if let Ok(json) = CString::new(std::slice::from_raw_parts(bytes, len)) {
            emit(id, SP_FILE_DRAG_CHANGED, json.as_ptr(), c"".as_ptr());
        }
    }
}

fn active(w: &WindowEntry, sequence: isize) -> bool {
    live(w)
        && TRACKING.with_borrow(|tracking| {
            tracking.get(&w.id).is_some_and(|state| {
                state.enabled
                    && state
                        .session
                        .as_ref()
                        .is_some_and(|session| session.sequence == sequence && session.active)
            })
        })
}

pub(super) unsafe fn entered(w: &WindowEntry, sender: Obj) -> Option<usize> {
    let sequence = sequence(sender)?;
    if !can_copy(sender) {
        return None;
    }
    let position = position(w, sender)?;
    let paths = paths(sender);
    if paths.is_empty() {
        return None;
    }

    let (duplicate, replaced) = TRACKING.with_borrow_mut(|tracking| {
        let Some(state) = tracking.get_mut(&w.id).filter(|state| state.enabled) else {
            return (false, false);
        };
        let Some(session) = state.session.as_mut() else {
            return (false, false);
        };
        if session.sequence == sequence && session.active {
            return (true, false);
        }
        (false, std::mem::replace(&mut session.active, false))
    });
    if duplicate {
        return Some(COPY);
    }
    if replaced {
        send(w.id, c"leave", None, None);
    }
    if !live(w) || !enabled(w) {
        return Some(0);
    }
    let started = TRACKING.with_borrow_mut(|tracking| {
        if let Some(state) = tracking.get_mut(&w.id) {
            if state.session.as_ref().is_some_and(|session| session.active) {
                return false;
            }
            state.session = Some(Session {
                sequence,
                active: true,
                position,
            });
            return true;
        }
        false
    });
    if !started {
        return Some(0);
    }
    send(w.id, c"enter", Some(position), Some(&paths));
    Some(if active(w, sequence) { COPY } else { 0 })
}

fn claimed(w: &WindowEntry, sequence: isize) -> Option<bool> {
    TRACKING.with_borrow(|tracking| {
        let state = tracking.get(&w.id)?;
        state
            .session
            .as_ref()
            .filter(|session| session.sequence == sequence)
            .map(|session| state.enabled && session.active)
    })
}

pub(super) unsafe fn updated(w: &WindowEntry, sender: Obj) -> Option<usize> {
    let sequence = sequence(sender)?;
    if !claimed(w, sequence)? || !can_copy(sender) {
        return Some(0);
    }
    let Some(position) = position(w, sender) else {
        return Some(0);
    };
    let changed = TRACKING.with_borrow_mut(|tracking| {
        tracking
            .get_mut(&w.id)
            .and_then(|state| state.session.as_mut())
            .is_some_and(|session| std::mem::replace(&mut session.position, position) != position)
    });
    if changed {
        send(w.id, c"over", Some(position), None);
    }
    Some(if active(w, sequence) { COPY } else { 0 })
}

pub(super) unsafe fn prepare(w: &WindowEntry, sender: Obj) -> Option<Bool> {
    let sequence = sequence(sender)?;
    Some(Bool::new(claimed(w, sequence)? && can_copy(sender)))
}

// Keep the claim through the terminal AppKit messages, even after settlement;
// WebKit did not get Enter for this drag and must not get its tail callbacks.
fn terminal(w: &WindowEntry, sequence: Option<isize>, ended: bool) -> Option<bool> {
    TRACKING.with_borrow_mut(|tracking| {
        let state = tracking.get_mut(&w.id)?;
        let session = state.session.as_mut().filter(|session| match sequence {
            Some(sequence) => session.sequence == sequence,
            // AppKit permits a nil sender on draggingExited:.
            None => session.active,
        })?;
        let active = std::mem::replace(&mut session.active, false);
        if ended {
            state.session = None;
        }
        Some(active)
    })
}

pub(super) unsafe fn left(w: &WindowEntry, sender: Obj, ended: bool) -> bool {
    let sequence = sequence(sender);
    if sequence.is_none() && ended {
        return false;
    }
    let Some(active) = terminal(w, sequence, ended) else {
        return false;
    };
    if active && live(w) {
        send(w.id, c"leave", None, None);
    }
    true
}

pub(super) unsafe fn dropped(w: &WindowEntry, sender: Obj) -> Option<Bool> {
    if !terminal(w, Some(sequence(sender)?), false)? {
        return Some(Bool::NO);
    }
    let position = position(w, sender);
    let paths = paths(sender);
    if position.is_none() || paths.is_empty() || !can_copy(sender) {
        if live(w) {
            send(w.id, c"leave", None, None);
        }
        return Some(Bool::NO);
    }
    if !live(w) {
        return Some(Bool::NO);
    }
    send(w.id, c"drop", position, Some(&paths));
    for path in paths {
        if !live(w) || !w.accepts_files.get() {
            break;
        }
        emit(w.id, SP_FILE_DROP, path.as_ptr(), ptr::null());
    }
    Some(Bool::YES)
}

#[cfg(feature = "native-probes")]
const FIXTURE_ID: i32 = 737;

#[cfg(feature = "native-probes")]
thread_local! {
    static FIXTURE_EVENTS: RefCell<Vec<(i32, String)>> = const { RefCell::new(Vec::new()) };
}

#[cfg(feature = "native-probes")]
pub(in crate::macos) unsafe fn file_drag_probe_event(id: i32, kind: i32, value: *const c_char) {
    if id == FIXTURE_ID && matches!(kind, SP_FILE_DRAG_CHANGED | SP_FILE_DROP) && !value.is_null() {
        let value = CStr::from_ptr(value).to_string_lossy().into_owned();
        FIXTURE_EVENTS.with_borrow_mut(|events| events.push((kind, value)));
    }
}

#[cfg(feature = "native-probes")]
pub(in crate::macos) unsafe fn file_drag_probe() {
    use super::super::{webview, window};
    use objc2::runtime::ClassBuilder;
    use objc2_foundation::NSSize;

    #[derive(Clone, Copy)]
    struct Info {
        owner: Obj,
        board: Obj,
        sequence: isize,
        location: NSPoint,
    }
    thread_local! { static INFO: Cell<Option<Info>> = const { Cell::new(None) }; }
    fn info() -> Info {
        INFO.get().expect("fixture drag information")
    }
    unsafe extern "C-unwind" fn owner(_: Obj, _: Sel) -> Obj {
        info().owner
    }
    unsafe extern "C-unwind" fn board(_: Obj, _: Sel) -> Obj {
        info().board
    }
    unsafe extern "C-unwind" fn number(_: Obj, _: Sel) -> isize {
        info().sequence
    }
    unsafe extern "C-unwind" fn location(_: Obj, _: Sel) -> NSPoint {
        info().location
    }
    unsafe extern "C-unwind" fn mask(_: Obj, _: Sel) -> usize {
        COPY
    }

    const ID: i32 = FIXTURE_ID;
    let screens: Obj = msg_send![class!(NSScreen), screens];
    let displays: usize = msg_send![screens, count];
    if displays == 0 {
        println!("SKIP: AppKit file drag probe requires a Window Server display");
        return;
    }
    assert_eq!(
        webview::sp_create_window(
            ID,
            c"File drag fixture".as_ptr(),
            300,
            180,
            c"about:blank".as_ptr(),
            null(),
            0,
            0,
            c"".as_ptr(),
            0
        ),
        1
    );
    let w = entry(ID).expect("owned fixture window");
    assert_eq!(sp_window_file_drag_enabled(ID, 1), 0);
    assert_eq!(window::sp_extra(ID, SP_DROPS, 1, null()), 1);
    assert_eq!(sp_window_file_drag_enabled(ID, 1), 1);

    let mut builder = ClassBuilder::new(c"SharpiteFileDragFixtureInfo", class!(NSObject)).unwrap();
    builder.add_method(
        sel!(draggingDestinationWindow),
        owner as unsafe extern "C-unwind" fn(_, _) -> _,
    );
    builder.add_method(
        sel!(draggingPasteboard),
        board as unsafe extern "C-unwind" fn(_, _) -> _,
    );
    builder.add_method(
        sel!(draggingSequenceNumber),
        number as unsafe extern "C-unwind" fn(_, _) -> _,
    );
    builder.add_method(
        sel!(draggingLocation),
        location as unsafe extern "C-unwind" fn(_, _) -> _,
    );
    builder.add_method(
        sel!(draggingSourceOperationMask),
        mask as unsafe extern "C-unwind" fn(_, _) -> _,
    );
    let sender: Obj = msg_send![builder.register(), new];
    let board: Obj = msg_send![class!(NSPasteboard), pasteboardWithUniqueName];
    let file = NSString::from_str("/tmp/Sharpite drag fixture.txt");
    let url: Obj = msg_send![class!(NSURL), fileURLWithPath: &*file];
    let urls: Obj = msg_send![class!(NSArray), arrayWithObject: url];
    let written: Bool = msg_send![board, writeObjects: urls];
    assert!(written.as_bool());

    let view = &*w.view.cast::<NSView>();
    let bounds = view.bounds();
    let window = &*w.window.cast::<objc2_app_kit::NSWindow>();
    let scale = window.backingScaleFactor();
    assert!(scale.is_finite() && scale > 0.0);
    let cursor = |x, y| {
        view.convertPoint_toView(
            NSPoint::new(
                bounds.origin.x + x,
                bounds.origin.y
                    + if view.isFlipped() {
                        y
                    } else {
                        bounds.size.height - y
                    },
            ),
            None,
        )
    };
    INFO.set(Some(Info {
        owner: w.window,
        board,
        sequence: 10,
        location: cursor(10.0, 20.0),
    }));
    let operation: usize = msg_send![w.view, draggingEntered: sender];
    assert_eq!(operation, COPY);
    assert_eq!(
        paths(sender).as_slice(),
        &[c"/tmp/Sharpite drag fixture.txt".to_owned()]
    );
    for (url, expected) in [
        ("file:///tmp/fixture.txt", Some(c"/tmp/fixture.txt")),
        (
            "file://LOCALHOST/tmp/fixture.txt",
            Some(c"/tmp/fixture.txt"),
        ),
        ("file://example.invalid/tmp/fixture.txt", None),
        ("https://example.invalid/tmp/fixture.txt", None),
    ] {
        let url = NSString::from_str(url);
        let url: Obj = msg_send![class!(NSURL), URLWithString: &*url];
        assert!(!url.is_null());
        assert_eq!(local_file_path(url).as_deref(), expected);
    }
    assert_eq!(
        content_pixels(
            NSPoint::new(12.0, 27.0),
            NSRect::new(NSPoint::new(2.0, 7.0), NSSize::new(80.0, 100.0)),
            true,
            NSSize::new(2.0, 2.0),
        ),
        (20.0, 40.0)
    );
    assert_eq!(
        content_pixels(
            NSPoint::new(-8.0, 87.0),
            NSRect::new(NSPoint::new(2.0, 7.0), NSSize::new(80.0, 100.0)),
            false,
            NSSize::new(2.0, 2.0),
        ),
        (-20.0, 40.0)
    );

    INFO.set(Some(Info {
        location: cursor(35.0, 42.0),
        ..info()
    }));
    let operation: usize = msg_send![w.view, draggingUpdated: sender];
    assert_eq!(operation, COPY);
    let accepted: Bool = msg_send![w.view, prepareForDragOperation: sender];
    assert!(accepted.as_bool());
    let _: () = msg_send![w.view, draggingExited: ptr::null_mut::<AnyObject>()];
    assert!(!active(&w, 10));
    let operation: usize = msg_send![w.view, draggingEntered: sender];
    assert_eq!(operation, COPY);
    let accepted: Bool = msg_send![w.view, performDragOperation: sender];
    assert!(accepted.as_bool());
    assert_eq!(claimed(&w, 10), Some(false));
    let _: () = msg_send![w.view, draggingEnded: sender];
    assert_eq!(claimed(&w, 10), None);

    INFO.set(Some(Info {
        sequence: 11,
        ..info()
    }));
    let operation: usize = msg_send![w.view, draggingEntered: sender];
    assert_eq!(operation, COPY);
    assert_eq!(sp_window_file_drag_enabled(ID, 0), 1);
    let operation: usize = msg_send![w.view, draggingUpdated: sender];
    assert_eq!(operation, 0);
    let _: () = msg_send![w.view, draggingEnded: sender];
    assert_eq!(claimed(&w, 11), None);
    let events = FIXTURE_EVENTS.with_borrow_mut(std::mem::take);
    assert_eq!(events.len(), 8);
    for (index, phase, point) in [
        (0, "enter", Some((10.0, 20.0))),
        (1, "over", Some((35.0, 42.0))),
        (2, "leave", None),
        (3, "enter", Some((35.0, 42.0))),
        (4, "drop", Some((35.0, 42.0))),
        (6, "enter", Some((35.0, 42.0))),
        (7, "leave", None),
    ] {
        let (kind, json) = &events[index];
        assert_eq!(*kind, SP_FILE_DRAG_CHANGED);
        assert!(
            json.contains(&format!("\"phase\":\"{phase}\"")),
            "unexpected drag payload {json}"
        );
        assert_event_position(json, point, scale);
    }
    assert_eq!(
        events[5],
        (SP_FILE_DROP, "/tmp/Sharpite drag fixture.txt".into())
    );
    webview::sp_close(ID);
    assert!(!TRACKING.with_borrow(|tracking| tracking.contains_key(&ID)));
    let _: () = msg_send![sender, release];
    let _: () = msg_send![board, releaseGlobally];
    INFO.set(None);
    println!(
        "PASS: AppKit file drag phase ownership, exclusive Drop/Leave, and backing coordinates"
    );
}

#[cfg(feature = "native-probes")]
unsafe fn assert_event_position(json: &str, point: Option<(f64, f64)>, scale: f64) {
    let data: Obj = msg_send![class!(NSData), dataWithBytes: json.as_ptr(), length: json.len()];
    let parsed: Obj = msg_send![class!(NSJSONSerialization), JSONObjectWithData: data,
        options: 0usize, error: ptr::null_mut::<Obj>()];
    assert!(!parsed.is_null(), "invalid drag payload: {json}");
    for (key, expected) in [("x", point.map(|p| p.0)), ("y", point.map(|p| p.1))] {
        let value: Obj = msg_send![parsed, objectForKey: &*NSString::from_str(key)];
        if let Some(expected) = expected {
            assert!(
                !value.is_null(),
                "{key} is missing from drag payload: {json}"
            );
            let actual: f64 = msg_send![value, doubleValue];
            assert!(
                (actual - expected * scale).abs() < 0.1,
                "{key} was {actual}, expected {expected} logical points at scale {scale}: {json}"
            );
        } else {
            assert!(value.is_null(), "{key} unexpectedly present: {json}");
        }
    }
}
