//! Manual GTK3 drag handling for windows that opt in to phased file events.
use super::*;
use std::{
    cell::{Cell, RefCell},
    collections::HashMap,
    ffi::{CStr, CString},
    fmt::Write,
    rc::Rc,
};

struct Drag(*mut GdkDragContext);

impl Drop for Drag {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.0.cast()) };
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Point(i64, i64);

struct Visit {
    drag: Rc<Drag>,
    epoch: u64,
    first: Point,
    latest: Point,
    entered: bool,
    leaving: bool,
    drop: Option<(Point, u32)>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Request {
    Preview,
    Drop(Point, u32),
}

struct Pending {
    drag: Rc<Drag>,
    epoch: u64,
    request: Request,
}

#[derive(Default)]
struct Destination {
    accepts_drops: bool,
    manual: bool,
    phases: bool,
    active: Option<Visit>,
    pending: HashMap<usize, Pending>,
}

thread_local! {
    static DESTINATIONS: RefCell<HashMap<i32, Destination>> = RefCell::new(HashMap::new());
    static EPOCH: Cell<u64> = const { Cell::new(0) };
}

impl Destination {
    fn retire_for(&mut self, context: *mut GdkDragContext) -> Option<bool> {
        let Some(active) = self
            .active
            .as_ref()
            .filter(|active| active.drag.0 != context)
        else {
            return Some(false);
        };
        if active.drop.is_some() {
            return None;
        }
        let leave = self.phases && active.entered;
        self.active.take();
        Some(leave)
    }

    fn request(&mut self, kind: Request) -> bool {
        let Some(visit) = &self.active else {
            return false;
        };
        if self.pending.len() >= 16 {
            return false;
        }
        let key = visit.drag.0 as usize;
        if self.pending.contains_key(&key) {
            return false;
        }
        self.pending.insert(
            key,
            Pending {
                drag: Rc::clone(&visit.drag),
                epoch: visit.epoch,
                request: kind,
            },
        );
        true
    }

    fn response(
        &mut self,
        context: *mut GdkDragContext,
        time: u32,
    ) -> Option<(Pending, Option<u32>)> {
        let pending = self.pending.remove(&(context as usize))?;
        let active = self
            .active
            .as_ref()
            .filter(|active| active.drag.0 == context && !active.leaving)?;
        if active.epoch == pending.epoch {
            return Some((pending, None));
        }
        // A re-entry may reuse GTK's context while the old preview is still
        // outstanding. Drain that reply before requesting this visit's data.
        let (kind, stamp) = if let Some((position, time)) = active.drop {
            (Request::Drop(position, time), time)
        } else if self.phases && !active.entered {
            (Request::Preview, time)
        } else {
            return None;
        };
        self.request(kind).then_some((pending, Some(stamp)))
    }
}

unsafe fn point(widget: *mut GtkWidget, x: i32, y: i32) -> Point {
    let scale = i64::from(gtk_widget_get_scale_factor(widget).max(1));
    Point(i64::from(x) * scale, i64::from(y) * scale)
}

fn payload(phase: &str, position: Option<Point>, paths: Option<&[CString]>) -> CString {
    let mut json = format!(r#"{{"phase":"{phase}""#);
    if let Some(Point(x, y)) = position {
        let _ = write!(json, r#","x":{x},"y":{y}"#);
    }
    if let Some(paths) = paths {
        json.push_str(r#","paths":["#);
        for (index, path) in paths.iter().enumerate() {
            if index != 0 {
                json.push(',');
            }
            json.push('"');
            for ch in path.to_string_lossy().chars() {
                match ch {
                    '"' => json.push_str("\\\""),
                    '\\' => json.push_str("\\\\"),
                    c if c <= '\u{1f}' => {
                        let _ = write!(json, "\\u{:04x}", c as u32);
                    }
                    c => json.push(c),
                }
            }
            json.push('"');
        }
        json.push(']');
    }
    json.push('}');
    CString::new(json).expect("JSON control characters are escaped")
}

unsafe fn publish(id: i32, phase: &str, position: Option<Point>, paths: Option<&[CString]>) {
    let value = payload(phase, position, paths);
    emit(id, SP_FILE_DRAG_CHANGED, value.as_ptr(), c"".as_ptr());
}

unsafe fn live(id: i32, w: *mut SharpiteWindow, widget: *mut GtkWidget) -> bool {
    QUITTING == 0 && lookup(id) == w && (*w).surface == widget
}

// Keep native acceptance identical to the already supported legacy path.
unsafe fn paths(selection: *mut GtkSelectionData) -> Vec<CString> {
    let mut paths = Vec::new();
    let uris = gtk_selection_data_get_uris(selection);
    if uris.is_null() {
        return paths;
    }
    let mut uri = uris;
    while !(*uri).is_null() {
        let mut host = null_mut();
        let path = g_filename_from_uri(*uri, &mut host, null_mut());
        if !path.is_null()
            && (host.is_null() || *host == 0 || CStr::from_ptr(host) == c"localhost")
            && g_path_is_absolute(path) != 0
        {
            let utf8 = g_filename_to_utf8(path, -1, null_mut(), null_mut(), null_mut());
            if !utf8.is_null() {
                paths.push(CStr::from_ptr(utf8).to_owned());
                g_free(utf8.cast());
            }
        }
        g_free(path.cast());
        g_free(host.cast());
        uri = uri.add(1);
    }
    g_strfreev(uris);
    paths
}

unsafe fn target(widget: *mut GtkWidget, drag: *mut GdkDragContext) -> GdkAtom {
    if gdk_drag_context_get_actions(drag) & GDK_ACTION_COPY == 0 {
        return null_mut();
    }
    gtk_drag_dest_find_target(widget, drag, null_mut())
}

fn visit(
    destination: &mut Destination,
    context: *mut GdkDragContext,
    position: Point,
) -> &mut Visit {
    if destination
        .active
        .as_ref()
        .is_none_or(|active| active.drag.0 != context)
    {
        let epoch = EPOCH.with(|counter| {
            let next = counter.get().wrapping_add(1);
            counter.set(next);
            next
        });
        unsafe { g_object_ref(context.cast()) };
        destination.active = Some(Visit {
            drag: Rc::new(Drag(context)),
            epoch,
            first: position,
            latest: position,
            entered: false,
            leaving: false,
            drop: None,
        });
    }
    destination.active.as_mut().expect("active drag")
}

unsafe extern "C" fn motion(
    widget: *mut GtkWidget,
    context: *mut GdkDragContext,
    x: i32,
    y: i32,
    time: u32,
    data: gpointer,
) -> gboolean {
    let w = data.cast::<SharpiteWindow>();
    let id = (*w).id;
    let atom = target(widget, context);
    if atom.is_null() {
        return 0;
    }
    let position = point(widget, x, y);
    let update = DESTINATIONS.with_borrow_mut(|all| {
        let state = all.get_mut(&id).filter(|state| state.accepts_drops)?;
        let enabled = state.phases;
        let retired = state.retire_for(context)?;
        let active = visit(state, context, position);
        active.leaving = false;
        let over = enabled && active.entered && active.latest != position && active.drop.is_none();
        active.latest = position;
        let preview =
            enabled && !active.entered && active.drop.is_none() && state.request(Request::Preview);
        Some((preview, over, retired))
    });
    let Some((preview, over, retired)) = update else {
        return 0;
    };
    gdk_drag_status(context, GDK_ACTION_COPY, time);
    if retired {
        publish(id, "leave", None, None);
        if !live(id, w, widget) {
            return 1;
        }
    }
    if preview {
        gtk_drag_get_data(widget, context, atom, time);
    } else if over {
        publish(id, "over", Some(position), None);
    }
    1
}

unsafe extern "C" fn drop_files(
    widget: *mut GtkWidget,
    context: *mut GdkDragContext,
    x: i32,
    y: i32,
    time: u32,
    data: gpointer,
) -> gboolean {
    let w = data.cast::<SharpiteWindow>();
    let id = (*w).id;
    let atom = target(widget, context);
    if atom.is_null() {
        return 0;
    }
    let position = point(widget, x, y);
    let update = DESTINATIONS.with_borrow_mut(|all| {
        let state = all.get_mut(&id).filter(|state| state.accepts_drops)?;
        let retired = state.retire_for(context)?;
        let active = visit(state, context, position);
        if active.drop.is_some() {
            return Some((true, false, retired));
        }
        active.leaving = false;
        active.drop = Some((position, time));
        if state.pending.contains_key(&(context as usize)) {
            return Some((true, false, retired));
        }
        let request = state.request(Request::Drop(position, time));
        if !request {
            state.active.as_mut().expect("active drag").drop = None;
        }
        Some((request, request, retired))
    });
    let Some((accept, request, retired)) = update else {
        return 0;
    };
    if retired {
        publish(id, "leave", None, None);
        if !live(id, w, widget) {
            return accept as gboolean;
        }
    }
    if request {
        gtk_drag_get_data(widget, context, atom, time);
    }
    accept as gboolean
}

unsafe extern "C" fn complete_leave(data: gpointer) -> gboolean {
    let (id, epoch) = *data.cast::<(i32, u64)>();
    let publish_leave = DESTINATIONS.with_borrow_mut(|all| {
        let Some(state) = all.get_mut(&id) else {
            return false;
        };
        if !state
            .active
            .as_ref()
            .is_some_and(|visit| visit.epoch == epoch && visit.leaving)
        {
            return false;
        }
        let visit = state.active.take().expect("leaving drag");
        state.phases && visit.entered
    });
    if publish_leave {
        publish(id, "leave", None, None);
    }
    0
}

unsafe extern "C" fn free_leave(data: gpointer) {
    drop(Box::from_raw(data.cast::<(i32, u64)>()));
}

unsafe extern "C" fn leave(
    _: *mut GtkWidget,
    context: *mut GdkDragContext,
    _: u32,
    data: gpointer,
) {
    let id = (*(data.cast::<SharpiteWindow>())).id;
    let epoch = DESTINATIONS.with_borrow_mut(|all| {
        let visit = all.get_mut(&id)?.active.as_mut()?;
        if visit.drag.0 != context || visit.leaving || visit.drop.is_some() {
            return None;
        }
        visit.leaving = true;
        Some(visit.epoch)
    });
    if let Some(epoch) = epoch {
        // GTK emits leave immediately before drop. Keep the visit for that signal.
        g_idle_add_full(
            G_PRIORITY_DEFAULT_IDLE as i32,
            Some(complete_leave),
            Box::into_raw(Box::new((id, epoch))).cast(),
            Some(free_leave),
        );
    }
}

unsafe extern "C" fn received(
    widget: *mut GtkWidget,
    context: *mut GdkDragContext,
    _: i32,
    _: i32,
    selection: *mut GtkSelectionData,
    _: u32,
    time: u32,
    data: gpointer,
) {
    let window = data.cast::<SharpiteWindow>();
    let id = (*window).id;
    let response = DESTINATIONS.with_borrow_mut(|all| all.get_mut(&id)?.response(context, time));
    let Some((pending, next)) = response else {
        return;
    };
    if let Some(time) = next {
        request_followup(id, window, widget, pending.drag.0, time);
        return;
    }
    let paths = paths(selection);
    match pending.request {
        Request::Preview => {
            let (enter, next) = DESTINATIONS.with_borrow_mut(|all| {
                let Some(state) = all.get_mut(&id) else {
                    return (None, None);
                };
                let phased = state.phases;
                let active = state.active.as_mut().expect("matching pending drag");
                let drop = active.drop;
                let enter = if phased && !active.leaving && !paths.is_empty() {
                    active.entered = true;
                    Some((active.first, active.latest))
                } else {
                    None
                };
                let next =
                    drop.filter(|(position, time)| state.request(Request::Drop(*position, *time)));
                (enter, next)
            });
            if let Some((first, latest)) = enter {
                publish(id, "enter", Some(first), Some(&paths));
                if latest != first && live(id, window, widget) {
                    publish(id, "over", Some(latest), None);
                }
            }
            if let Some((_, time)) = next {
                if live(id, window, widget)
                    && DESTINATIONS
                        .with_borrow(|all| all.get(&id).is_some_and(|state| state.accepts_drops))
                {
                    request_followup(id, window, widget, pending.drag.0, time);
                }
            }
        }
        Request::Drop(position, time) => {
            let (phased, entered) = DESTINATIONS.with_borrow_mut(|all| {
                let state = all.get_mut(&id).expect("matching pending destination");
                let active = state.active.take().expect("matching drop");
                (state.phases, active.entered)
            });
            gtk_drag_finish(context, (!paths.is_empty()) as gboolean, 0, time);
            if !live(id, window, widget) {
                return;
            }
            if phased {
                if !paths.is_empty() {
                    if !entered {
                        publish(id, "enter", Some(position), Some(&paths));
                    }
                    if live(id, window, widget) {
                        publish(id, "drop", Some(position), Some(&paths));
                    }
                } else if entered {
                    publish(id, "leave", None, None);
                }
            }
            for path in paths {
                if !live(id, window, widget) {
                    break;
                }
                emit(id, SP_FILE_DROP, path.as_ptr(), null_mut());
            }
        }
    }
}

unsafe fn request_followup(
    id: i32,
    window: *mut SharpiteWindow,
    widget: *mut GtkWidget,
    context: *mut GdkDragContext,
    time: u32,
) {
    let atom = target(widget, context);
    if !atom.is_null() {
        gtk_drag_get_data(widget, context, atom, time);
        return;
    }

    // GTK cannot deliver a callback for the follow-up selection we never sent.
    DESTINATIONS.with_borrow_mut(|all| {
        if let Some(state) = all.get_mut(&id) {
            state.pending.remove(&(context as usize));
        }
    });
    if stop(id) && live(id, window, widget) {
        publish(id, "leave", None, None);
    }
}

unsafe fn stop(id: i32) -> bool {
    let active = DESTINATIONS.with_borrow_mut(|all| {
        let state = all.get_mut(&id)?;
        let visit = state.active.take()?;
        Some((state.phases && visit.entered, visit))
    });
    let Some((entered, visit)) = active else {
        return false;
    };
    if let Some((_, time)) = visit.drop {
        gtk_drag_finish(visit.drag.0, 0, 0, time);
    }
    entered
}

pub(super) unsafe fn set_drops(w: *mut SharpiteWindow, accepts: bool) -> bool {
    let id = (*w).id;
    let (is_manual, changed) = DESTINATIONS.with_borrow_mut(|all| {
        let state = all.entry(id).or_default();
        let changed = state.accepts_drops != accepts;
        state.accepts_drops = accepts;
        (state.manual, changed)
    });
    if !is_manual {
        return false;
    }
    if !changed {
        return true;
    }
    let widget = (*w).surface;
    if accepts {
        configure(widget);
    } else {
        gtk_drag_dest_unset(widget);
        stop(id);
    }
    true
}

pub(super) unsafe fn destroyed(id: i32) {
    stop(id);
    DESTINATIONS.with_borrow_mut(|all| {
        all.remove(&id);
    });
}

unsafe fn configure(widget: *mut GtkWidget) {
    let mut entry = GtkTargetEntry {
        target: c"text/uri-list".as_ptr().cast_mut(),
        flags: 0,
        info: 0,
    };
    gtk_drag_dest_set(widget, 0, &mut entry, 1, GDK_ACTION_COPY);
    gtk_drag_dest_set_track_motion(widget, 1);
}

#[no_mangle]
pub unsafe extern "C" fn sp_window_file_drag_enabled(id: i32, enabled: i32) -> i32 {
    if !matches!(enabled, 0 | 1) || QUITTING != 0 {
        return 0;
    }
    let w = lookup(id);
    if w.is_null() {
        return 0;
    }
    let first_manual = DESTINATIONS.with_borrow_mut(|all| {
        let state = all.entry(id).or_default();
        if enabled != 0 && !state.accepts_drops {
            return None;
        }
        let enabled = enabled != 0;
        if state.phases != enabled {
            if let Some(visit) = state.active.as_mut() {
                visit.entered = false;
                visit.first = visit.latest;
            }
        }
        state.phases = enabled;
        let first = state.phases && !state.manual;
        state.manual |= state.phases;
        Some(first)
    });
    let Some(first_manual) = first_manual else {
        return 0;
    };
    if first_manual {
        window::disconnect_legacy_drop(w);
        let widget = (*w).surface;
        configure(widget);
        for (name, callback) in [
            (c"drag-motion", motion as *const ()),
            (c"drag-drop", drop_files as *const ()),
            (c"drag-leave", leave as *const ()),
            (c"drag-data-received", received as *const ()),
        ] {
            g_signal_connect_data(
                widget.cast(),
                name.as_ptr(),
                Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                    callback,
                )),
                w.cast(),
                None,
                0,
            );
        }
    }
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn drag_event_encoding_preserves_unicode_quotes_and_path_controls() {
        let paths = [c"/tmp/a\"b\\\n.txt".to_owned(), c"/tmp/窓".to_owned()];
        assert_eq!(
            payload("enter", Some(Point(-22, 14)), Some(&paths))
                .to_str()
                .unwrap(),
            r#"{"phase":"enter","x":-22,"y":14,"paths":["/tmp/a\"b\\\u000a.txt","/tmp/窓"]}"#
        );
        assert_eq!(
            payload("leave", None, None).to_str().unwrap(),
            r#"{"phase":"leave"}"#
        );
    }

    #[test]
    fn drag_reentry_drains_old_preview_before_requesting_drop_data() {
        unsafe {
            // Routing only uses context identity and its GObject reference.
            let context: *mut GdkDragContext =
                g_object_new(g_object_get_type(), null_mut::<c_char>()).cast();
            let mut state = Destination {
                phases: true,
                ..Destination::default()
            };
            let point = Point(13, 30);
            let epoch = visit(&mut state, context, point).epoch;
            assert!(state.request(Request::Preview));
            state.active.take();
            let reentered = visit(&mut state, context, point);
            assert_ne!(reentered.epoch, epoch);
            reentered.drop = Some((point, 90));
            assert!(!state.request(Request::Drop(point, 90)));
            let (stale, next) = state
                .response(context, 70)
                .expect("restart pending selection");
            assert_eq!(stale.epoch, epoch);
            assert_eq!(next, Some(90));
            let (commit, next) = state.response(context, 91).expect("fresh drop data");
            assert_eq!(commit.request, Request::Drop(point, 90));
            assert_eq!(next, None);
            g_object_unref(context.cast());
        }
    }

    #[cfg(feature = "linux-fixtures")]
    mod x11 {
        use super::*;
        use std::time::{Duration, Instant};

        thread_local! {
            static EVENTS_SEEN: RefCell<Vec<(i32, i32, String)>> = const { RefCell::new(Vec::new()) };
            static DRAG_STARTED: Cell<bool> = const { Cell::new(false) };
        }

        unsafe extern "C" fn event(
            id: i32,
            kind: i32,
            value: *const c_char,
            _: *const c_char,
        ) -> i32 {
            if matches!(kind, SP_FILE_DROP | SP_FILE_DRAG_CHANGED) && !value.is_null() {
                EVENTS_SEEN.with_borrow_mut(|events| {
                    events.push((
                        id,
                        kind,
                        CStr::from_ptr(value).to_string_lossy().into_owned(),
                    ));
                });
            }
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

        unsafe extern "C" fn provide(
            _: *mut GtkWidget,
            _: *mut GdkDragContext,
            selection: *mut GtkSelectionData,
            _: u32,
            _: u32,
            _: gpointer,
        ) {
            let mut uris = [
                c"file:///tmp/sharpite%20drag.txt".as_ptr().cast_mut(),
                c"https://example.invalid/rejected".as_ptr().cast_mut(),
                null_mut(),
            ];
            gtk_selection_data_set_uris(selection, uris.as_mut_ptr());
        }

        unsafe extern "C" fn drag_started(_: *mut GtkWidget, _: *mut GdkDragContext, _: gpointer) {
            DRAG_STARTED.set(true);
        }

        unsafe fn wait_until(ready: impl Fn() -> bool) -> bool {
            let deadline = Instant::now() + Duration::from_secs(5);
            loop {
                while g_main_context_iteration(null_mut(), 0) != 0 {}
                if ready() {
                    return true;
                }
                if Instant::now() >= deadline {
                    return false;
                }
                std::thread::sleep(Duration::from_millis(5));
            }
        }

        unsafe fn pump_until(expected: &str, ready: impl Fn() -> bool) {
            assert!(
                wait_until(ready),
                "GTK drag did not reach {expected}: {:?}",
                EVENTS_SEEN.with_borrow(|seen| seen.clone())
            );
        }

        unsafe fn placement(
            display: *mut Display,
            top: *mut GtkWidget,
            widget: *mut GtkWidget,
            points: &[(i32, i32)],
        ) -> (Option<[i32; 4]>, bool, [Window; 2]) {
            let native = gtk_widget_get_window(top);
            let client = gtk_widget_get_window(widget);
            if native.is_null() || client.is_null() || gdk_window_is_viewable(client) == 0 {
                return (None, false, [0; 2]);
            }
            let mut frame: GdkRectangle = std::mem::zeroed();
            gdk_window_get_frame_extents(native, &mut frame);
            let bounds = Some([frame.x, frame.y, frame.width, frame.height]);
            let (mut root, mut parent, mut children, mut count) = (0, 0, null_mut(), 0);
            let tree = XQueryTree(
                display,
                gdk_x11_window_get_xid(native),
                &mut root,
                &mut parent,
                &mut children,
                &mut count,
            );
            if !children.is_null() {
                XFree(children.cast());
            }
            if tree == 0 || parent == 0 || parent == root {
                return (bounds, false, [root, parent]);
            }

            let (mut x, mut y) = (0, 0);
            let hits = gdk_window_get_origin(client, &mut x, &mut y) != 0
                && points.iter().all(|&(dx, dy)| {
                    let (mut rx, mut ry, mut hit) = (0, 0, 0);
                    XTranslateCoordinates(
                        display,
                        root,
                        root,
                        x + dx,
                        y + dy,
                        &mut rx,
                        &mut ry,
                        &mut hit,
                    ) != 0
                        && hit == parent
                });
            (bounds, hits, [root, parent])
        }

        fn disjoint([x, y, w, h]: [i32; 4], [a, b, c, d]: [i32; 4]) -> bool {
            x + w <= a || a + c <= x || y + h <= b || b + d <= y
        }

        fn phase(id: i32, name: &str) -> bool {
            let prefix = format!(r#"{{"phase":"{name}""#);
            EVENTS_SEEN.with_borrow(|events| {
                events.iter().any(|(window, kind, value)| {
                    *window == id && *kind == SP_FILE_DRAG_CHANGED && value.starts_with(&prefix)
                })
            })
        }

        #[test]
        #[ignore = "requires an isolated Xvfb display with XTEST and Openbox"]
        fn gtk_file_drag_phases_follow_owned_x11_pointer_and_preserve_legacy_drop() {
            unsafe {
                assert_eq!(
                    std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
                    Ok("1")
                );
                let display_name = std::env::var("DISPLAY").expect("private X11 display");
                assert_eq!(
                    std::env::var("SHARPITE_HOTKEY_TEST_DISPLAY").as_deref(),
                    Ok(display_name.as_str())
                );
                assert_eq!(window::sp_chromium_mode(), 1);
                assert_eq!(window::sp_init(Some(event), Some(asset), Some(upload)), 1);
                let display = gdk_display_get_default();
                let screen = gdk_display_get_default_screen(display);
                let x11 = gdk_x11_display_get_xdisplay(display);
                assert!(!x11.is_null());
                pump_until("Openbox EWMH ownership", || {
                    let name = gdk_x11_screen_get_window_manager_name(screen);
                    !name.is_null() && CStr::from_ptr(name) == c"Openbox"
                });
                for (id, x) in [(1, 320), (2, 620)] {
                    assert_eq!(
                        window::sp_create_window(
                            id,
                            c"GTK drag target".as_ptr(),
                            180,
                            130,
                            c"about:blank".as_ptr(),
                            c"".as_ptr(),
                            0,
                            0,
                            c"".as_ptr(),
                            0
                        ),
                        1
                    );
                    gtk_window_move((*lookup(id)).window.cast(), x, 200);
                    assert_eq!(window::sp_extra(id, SP_DROPS, 1, null_mut()), 1);
                    assert_eq!(sp_window_file_drag_enabled(id, 1), 1);
                }
                let source = gtk_window_new(GTK_WINDOW_TOPLEVEL);
                let source_item = gtk_event_box_new();
                gtk_container_add(source.cast(), source_item);
                gtk_window_set_default_size(source.cast(), 150, 100);
                gtk_window_move(source.cast(), 50, 200);
                let mut uri_type = GtkTargetEntry {
                    target: c"text/uri-list".as_ptr().cast_mut(),
                    flags: 0,
                    info: 0,
                };
                gtk_drag_source_set(
                    source_item,
                    GDK_BUTTON1_MASK,
                    &mut uri_type,
                    1,
                    GDK_ACTION_COPY,
                );
                g_signal_connect_data(
                    source_item.cast(),
                    c"drag-data-get".as_ptr(),
                    Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                        provide as *const (),
                    )),
                    null_mut(),
                    None,
                    0,
                );
                g_signal_connect_data(
                    source_item.cast(),
                    c"drag-begin".as_ptr(),
                    Some(std::mem::transmute::<*const (), unsafe extern "C" fn()>(
                        drag_started as *const (),
                    )),
                    null_mut(),
                    None,
                    0,
                );
                gtk_widget_show_all(source);
                let first = (*lookup(1)).surface;
                let second = (*lookup(2)).surface;
                let windows: [(_, _, &[(i32, i32)]); 3] = [
                    (source, source_item, &[(25, 30), (60, 36)]),
                    ((*lookup(1)).window, first, &[(31, 40), (70, 56)]),
                    ((*lookup(2)).window, second, &[(45, 54)]),
                ];
                let observed = Cell::new([(None, false, [0; 2]); 3]);
                let screen = XDefaultScreen(x11);
                let screen_width = XDisplayWidth(x11, screen);
                let screen_height = XDisplayHeight(x11, screen);
                // Openbox places the frames asynchronously. Check the actual
                // drag points against the reparented frames before injecting input.
                assert!(
                    wait_until(|| {
                        let current = windows.map(|(top, widget, points)| placement(x11, top, widget, points));
                        observed.set(current);
                        let [(Some(a), true, _), (Some(b), true, _), (Some(c), true, _)] = current else {
                            return false;
                        };
                        [a, b, c].into_iter().all(|[x, y, w, h]| {
                            w > 0 && h > 0 && x >= 0 && y >= 0 && x + w <= screen_width && y + h <= screen_height
                        }) && disjoint(a, b) && disjoint(a, c) && disjoint(b, c)
                    }),
                    "GTK drag windows did not reach distinct visible Openbox frames (bounds, hit, root/parent): {:?}",
                    observed.get()
                );

                let move_to = |widget, x, y| {
                    let mut root_x = 0;
                    let mut root_y = 0;
                    let native = gtk_widget_get_window(widget);
                    assert!(!native.is_null());
                    assert_ne!(gdk_window_get_origin(native, &mut root_x, &mut root_y), 0);
                    assert_ne!(
                        XTestFakeMotionEvent(x11, XDefaultScreen(x11), root_x + x, root_y + y, 0),
                        0
                    );
                    XSync(x11, 0);
                    let deadline = Instant::now() + Duration::from_millis(80);
                    pump_until("pointer motion", || Instant::now() >= deadline);
                };
                move_to(source_item, 25, 30);
                assert_ne!(XTestFakeButtonEvent(x11, 1, 1, 0), 0);
                XSync(x11, 0);
                move_to(source_item, 60, 36);
                pump_until("source drag-begin", || DRAG_STARTED.get());
                move_to(first, 31, 40);
                pump_until("first target enter", || phase(1, "enter"));
                move_to(first, 70, 56);
                pump_until("first target over", || phase(1, "over"));
                move_to(second, 45, 54);
                pump_until("first target leave and second target enter", || {
                    phase(1, "leave") && phase(2, "enter")
                });
                assert_ne!(XTestFakeButtonEvent(x11, 1, 0, 0), 0);
                XSync(x11, 0);
                pump_until("second target drop", || phase(2, "drop"));
                assert!(!phase(2, "leave"));
                let expected = payload(
                    "drop",
                    Some(Point(45, 54)),
                    Some(&[c"/tmp/sharpite drag.txt".to_owned()]),
                );
                EVENTS_SEEN.with_borrow(|events| {
                    assert!(events.iter().any(|event| event
                        == &(
                            2,
                            SP_FILE_DRAG_CHANGED,
                            expected.to_str().unwrap().to_owned()
                        )));
                    assert!(events.contains(&(
                        2,
                        SP_FILE_DROP,
                        "/tmp/sharpite drag.txt".to_owned()
                    )));
                    assert!(!events
                        .iter()
                        .any(|(id, kind, _)| *id == 1 && *kind == SP_FILE_DROP));
                });
                gtk_widget_destroy(source);
                window::sp_close(1);
                window::sp_close(2);
                pump_until("closing the target windows", || {
                    lookup(1).is_null() && lookup(2).is_null()
                });
                println!(
                    "PASS: GTK X11 real file drag enter, over, leave and drop with legacy delivery"
                );
            }
        }
    }
}
