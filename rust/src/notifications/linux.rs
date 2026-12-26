//! Freedesktop notification service. All state and callbacks are confined to the
//! GTK main context; C# callbacks and GLib calls run only after releasing borrows.
use super::*;
use crate::gtk::*;
use std::{
    cell::{Cell, RefCell},
    collections::{HashMap, HashSet, VecDeque},
    ffi::{c_char, CStr, CString},
    ptr::{null, null_mut},
};

const SERVICE: &CStr = c"org.freedesktop.Notifications";
const PATH: &CStr = c"/org/freedesktop/Notifications";
const IFACE: &CStr = c"org.freedesktop.Notifications";
#[derive(Default)]
struct Capabilities {
    actions: bool,
    body_markup: bool,
}
struct Active {
    server: u32,
    sink: Sink,
    actions: HashSet<String>,
}
enum PendingKind {
    Show {
        request: Request,
    },
    Remove {
        id: String,
        server: u32,
    },
    Clear {
        remaining: VecDeque<(String, u32)>,
        current: (String, u32),
    },
}
struct Pending {
    sink: Sink,
    kind: PendingKind,
}
#[derive(Default)]
struct State {
    instance: u64,
    generation: u64,
    bus: *mut GDBusConnection,
    cancel: *mut GCancellable,
    watch: u32,
    action_signal: u32,
    close_signal: u32,
    owner: Option<CString>,
    caps: Option<Capabilities>,
    unavailable: bool,
    waiting: Vec<(Request, Sink)>,
    pending: HashMap<u64, Pending>,
    active: HashMap<String, Active>,
    next: u64,
}
thread_local! {static STATE:RefCell<State>=RefCell::new(State::default());static IDS:Cell<u64>=const {Cell::new(0)};}
fn next_id() -> u64 {
    IDS.with(|v| {
        let next = v.get().wrapping_add(1).max(1);
        v.set(next);
        next
    })
}
fn valid_actions(actions: &[Action]) -> bool {
    actions
        .iter()
        .all(|a| !a.reply && a.id != "default" && a.id != "dismiss")
}
fn urgency(priority: i32) -> u8 {
    match priority {
        0 => 0,
        2 | 3 => 2,
        _ => 1,
    }
}
fn to_c(value: &str) -> CString {
    CString::new(value).expect("notification request strings have no NUL")
}
struct Call {
    generation: u64,
    token: u64,
}

/// Initialize only when the opt-in API is used. GIO keeps the session-bus
/// connection referenced until Shutdown, preserving daemon-owned notifications.
unsafe fn initialize() -> bool {
    if STATE.with(|s| !s.borrow().bus.is_null()) {
        return true;
    }
    let bus = g_bus_get_sync(G_BUS_TYPE_SESSION, null_mut(), null_mut());
    if bus.is_null() {
        return false;
    }
    let cancel = g_cancellable_new();
    if cancel.is_null() {
        g_object_unref(bus.cast());
        return false;
    }
    let instance = next_id();
    STATE.with(|s| {
        *s.borrow_mut() = State {
            instance,
            generation: next_id(),
            bus,
            cancel,
            ..State::default()
        };
    });
    let watch = g_bus_watch_name_on_connection(
        bus,
        SERVICE.as_ptr(),
        G_BUS_NAME_WATCHER_FLAGS_AUTO_START,
        Some(appeared),
        Some(vanished),
        instance as usize as gpointer,
        None,
    );
    if watch == 0 {
        let _ = shutdown_inner();
        return false;
    }
    STATE.with(|s| s.borrow_mut().watch = watch);
    true
}
type Retired = Vec<(String, Sink)>;
fn take_active(state: &mut State) -> Retired {
    state
        .active
        .drain()
        .map(|(id, active)| (id, active.sink))
        .collect()
}
fn retire_all(retired: Retired) {
    for (id, sink) in retired {
        sink.retire(&id);
    }
}
unsafe fn shutdown_inner() -> (Vec<Sink>, Retired) {
    let old = STATE.with(|s| std::mem::take(&mut *s.borrow_mut()));
    if old.watch != 0 {
        g_bus_unwatch_name(old.watch);
    }
    if !old.bus.is_null() {
        if old.action_signal != 0 {
            g_dbus_connection_signal_unsubscribe(old.bus, old.action_signal);
        }
        if old.close_signal != 0 {
            g_dbus_connection_signal_unsubscribe(old.bus, old.close_signal);
        }
    }
    if !old.cancel.is_null() {
        g_cancellable_cancel(old.cancel);
        g_object_unref(old.cancel.cast());
    }
    if !old.bus.is_null() {
        g_object_unref(old.bus.cast());
    }
    let pending = old
        .waiting
        .into_iter()
        .map(|(_, sink)| sink)
        .chain(old.pending.into_values().map(|p| p.sink))
        .collect();
    let retired = old
        .active
        .into_iter()
        .map(|(id, active)| (id, active.sink))
        .collect();
    (pending, retired)
}
unsafe fn reset_owner(
    instance: u64,
    owner: Option<&CStr>,
) -> Option<(
    u64,
    *mut GDBusConnection,
    *mut GCancellable,
    Vec<Sink>,
    Retired,
)> {
    let (old_cancel, old_action, old_close, bus, generation, failures, retired) =
        STATE.with(|s| {
            let mut s = s.borrow_mut();
            if s.instance != instance || s.bus.is_null() {
                return None;
            }
            let old_cancel = s.cancel;
            let action = std::mem::take(&mut s.action_signal);
            let close = std::mem::take(&mut s.close_signal);
            let mut failures = s.pending.drain().map(|(_, p)| p.sink).collect::<Vec<_>>();
            if owner.is_none() {
                failures.extend(s.waiting.drain(..).map(|(_, sink)| sink));
            }
            let retired = take_active(&mut s);
            s.owner = owner.map(CStr::to_owned);
            s.caps = None;
            s.unavailable = owner.is_none();
            s.generation = next_id();
            s.cancel = null_mut();
            Some((
                old_cancel,
                action,
                close,
                s.bus,
                s.generation,
                failures,
                retired,
            ))
        })?;
    if old_action != 0 {
        g_dbus_connection_signal_unsubscribe(bus, old_action);
    }
    if old_close != 0 {
        g_dbus_connection_signal_unsubscribe(bus, old_close);
    }
    if !old_cancel.is_null() {
        g_cancellable_cancel(old_cancel);
        g_object_unref(old_cancel.cast());
    }
    let cancel = g_cancellable_new();
    if cancel.is_null() {
        return Some((generation, bus, null_mut(), failures, retired));
    }
    let installed = STATE.with(|s| {
        let mut s = s.borrow_mut();
        if s.instance == instance && s.generation == generation {
            s.cancel = cancel;
            true
        } else {
            false
        }
    });
    if !installed {
        g_object_unref(cancel.cast());
        return Some((generation, bus, null_mut(), failures, retired));
    }
    Some((generation, bus, cancel, failures, retired))
}
unsafe extern "C" fn appeared(
    bus: *mut GDBusConnection,
    _: *const c_char,
    owner: *const c_char,
    context: gpointer,
) {
    if owner.is_null() {
        return;
    }
    let instance = context as usize as u64;
    let owner = CStr::from_ptr(owner).to_owned();
    let Some((generation, _, cancel, failed, retired)) = reset_owner(instance, Some(&owner)) else {
        return;
    };
    retire_all(retired);
    for sink in failed {
        sink.complete(Status::Unavailable);
    }
    if !STATE.with(|s| s.borrow().generation == generation && s.borrow().instance == instance) {
        return;
    }
    if cancel.is_null() {
        fail_waiting(generation, Status::Unavailable);
        return;
    }
    let action = g_dbus_connection_signal_subscribe(
        bus,
        owner.as_ptr(),
        IFACE.as_ptr(),
        c"ActionInvoked".as_ptr(),
        PATH.as_ptr(),
        null(),
        G_DBUS_SIGNAL_FLAGS_NONE,
        Some(signal),
        generation as usize as gpointer,
        None,
    );
    let close = g_dbus_connection_signal_subscribe(
        bus,
        owner.as_ptr(),
        IFACE.as_ptr(),
        c"NotificationClosed".as_ptr(),
        PATH.as_ptr(),
        null(),
        G_DBUS_SIGNAL_FLAGS_NONE,
        Some(signal),
        generation as usize as gpointer,
        None,
    );
    let valid = STATE.with(|s| {
        let mut s = s.borrow_mut();
        if s.generation != generation {
            return false;
        }
        s.action_signal = action;
        s.close_signal = close;
        true
    });
    if !valid {
        if action != 0 {
            g_dbus_connection_signal_unsubscribe(bus, action);
        }
        if close != 0 {
            g_dbus_connection_signal_unsubscribe(bus, close);
        }
        return;
    }
    g_dbus_connection_call(
        bus,
        owner.as_ptr(),
        PATH.as_ptr(),
        IFACE.as_ptr(),
        c"GetCapabilities".as_ptr(),
        null_mut(),
        c"(as)".as_ptr().cast(),
        G_DBUS_CALL_FLAGS_NONE,
        5000,
        cancel,
        Some(capabilities_done),
        generation as usize as gpointer,
    );
}
unsafe extern "C" fn vanished(_: *mut GDBusConnection, _: *const c_char, context: gpointer) {
    let Some((_, _, _, failed, retired)) = reset_owner(context as usize as u64, None) else {
        return;
    };
    retire_all(retired);
    for sink in failed {
        sink.complete(Status::Unavailable);
    }
}
fn fail_waiting(generation: u64, status: Status) {
    let waiters = STATE.with(|s| {
        let mut s = s.borrow_mut();
        if s.generation != generation {
            return Vec::new();
        }
        s.unavailable = true;
        std::mem::take(&mut s.waiting)
    });
    for (_, sink) in waiters {
        sink.complete(status);
    }
}
unsafe fn finish_call(source: *mut GObject, result: *mut GAsyncResult) -> Option<*mut GVariant> {
    let mut error = null_mut();
    let value = g_dbus_connection_call_finish(source.cast(), result, &mut error);
    if !error.is_null() {
        g_error_free(error);
    }
    if value.is_null() {
        None
    } else {
        Some(value)
    }
}
unsafe extern "C" fn capabilities_done(
    source: *mut GObject,
    result: *mut GAsyncResult,
    context: gpointer,
) {
    let generation = context as usize as u64;
    let reply = finish_call(source, result);
    let Some(reply) = reply else {
        fail_waiting(generation, Status::Unavailable);
        return;
    };
    let array = g_variant_get_child_value(reply, 0);
    let mut caps = Capabilities::default();
    for i in 0..g_variant_n_children(array) {
        let child = g_variant_get_child_value(array, i);
        let text = g_variant_get_string(child, null_mut());
        if !text.is_null() {
            match CStr::from_ptr(text).to_bytes() {
                b"actions" => caps.actions = true,
                b"body-markup" => caps.body_markup = true,
                _ => {}
            }
        }
        g_variant_unref(child);
    }
    g_variant_unref(array);
    g_variant_unref(reply);
    let waiting = STATE.with(|s| {
        let mut s = s.borrow_mut();
        if s.generation != generation {
            return Vec::new();
        }
        s.caps = Some(caps);
        std::mem::take(&mut s.waiting)
    });
    for (request, sink) in waiting {
        dispatch_ready(request, sink);
    }
}
unsafe extern "C" fn signal(
    _: *mut GDBusConnection,
    sender: *const c_char,
    _: *const c_char,
    _: *const c_char,
    name: *const c_char,
    params: *mut GVariant,
    context: gpointer,
) {
    if sender.is_null() || name.is_null() {
        return;
    }
    let generation = context as usize as u64;
    let mut server = 0u32;
    let name = CStr::from_ptr(name).to_bytes();
    if name == b"ActionInvoked" {
        if g_variant_is_of_type(params, c"(us)".as_ptr().cast()) == 0 {
            return;
        }
        let mut action: *const c_char = null();
        g_variant_get(params, c"(u&s)".as_ptr(), &mut server, &mut action);
        if action.is_null() {
            return;
        }
        let Ok(action) = CStr::from_ptr(action).to_str() else {
            return;
        };
        let target = STATE.with(|s| {
            let s = s.borrow();
            if s.generation != generation
                || s.owner
                    .as_ref()
                    .is_none_or(|o| o.as_c_str() != CStr::from_ptr(sender))
            {
                return None;
            }
            s.active.iter().find_map(|(id, a)| {
                if a.server == server && (action == "default" || a.actions.contains(action)) {
                    Some((a.sink, id.clone(), action.to_string()))
                } else {
                    None
                }
            })
        });
        if let Some((sink, id, action)) = target {
            sink.action(&id, &action, "");
        }
    } else if name == b"NotificationClosed" {
        if g_variant_is_of_type(params, c"(uu)".as_ptr().cast()) == 0 {
            return;
        }
        let mut reason = 0u32;
        g_variant_get(params, c"(uu)".as_ptr(), &mut server, &mut reason);
        let target = STATE.with(|s| {
            let mut s = s.borrow_mut();
            if s.generation != generation
                || s.owner
                    .as_ref()
                    .is_none_or(|o| o.as_c_str() != CStr::from_ptr(sender))
            {
                return None;
            }
            let id = s
                .active
                .iter()
                .find_map(|(id, a)| (a.server == server).then(|| id.clone()))?;
            let active = s.active.remove(&id)?;
            Some((active.sink, id))
        });
        if let Some((sink, id)) = target {
            if reason == 2 {
                sink.action(&id, "dismiss", "");
            } else {
                sink.retire(&id);
            }
        }
    }
}
unsafe fn call_pending(pending: Pending, method: &CStr, params: *mut GVariant, reply_type: &CStr) {
    let sink = pending.sink;
    let target = STATE.with(|s| {
        let mut s = s.borrow_mut();
        let owner = s.owner.clone()?;
        if s.bus.is_null() || s.cancel.is_null() {
            return None;
        }
        let token = s.next.checked_add(1)?;
        s.next = token;
        let generation = s.generation;
        let bus = s.bus;
        let cancel = s.cancel;
        s.pending.insert(token, pending);
        Some((token, generation, bus, cancel, owner))
    });
    let Some((token, generation, bus, cancel, owner)) = target else {
        g_variant_unref(g_variant_ref_sink(params));
        sink.complete(Status::Unavailable);
        return;
    };
    let context = Box::into_raw(Box::new(Call { generation, token }));
    g_dbus_connection_call(
        bus,
        owner.as_ptr(),
        PATH.as_ptr(),
        IFACE.as_ptr(),
        method.as_ptr(),
        params,
        reply_type.as_ptr().cast(),
        G_DBUS_CALL_FLAGS_NONE,
        10000,
        cancel,
        Some(operation_done),
        context.cast(),
    );
}
unsafe fn call_close(sink: Sink, kind: PendingKind, server: u32) {
    let params = g_variant_new(c"(u)".as_ptr(), server);
    call_pending(Pending { sink, kind }, c"CloseNotification", params, c"()");
}
fn insert_active(id: String, active: Active) -> Retired {
    STATE.with(|state| {
        let mut state = state.borrow_mut();
        let mut retired = Vec::new();
        // A daemon may reuse an ID (for example via a vendor grouping hint).
        // Do not retire a previous notification with the same app ID: the new
        // successful Show is replacing it and owns the managed entry now.
        state.active.retain(|old_id, old| {
            if old.server == active.server {
                if old_id != &id {
                    retired.push((old_id.clone(), old.sink));
                }
                false
            } else {
                true
            }
        });
        state.active.insert(id, active);
        retired
    })
}
fn close_active(id: &str, server: u32, accepted: bool) -> (bool, Option<Sink>) {
    STATE.with(|state| {
        let mut state = state.borrow_mut();
        let current = state.active.get(id).map(|active| active.server);
        let retired = if accepted && current == Some(server) {
            state.active.remove(id).map(|active| active.sink)
        } else {
            None
        };
        (current != Some(server), retired)
    })
}
unsafe fn show(request: Request, sink: Sink) {
    let info = STATE.with(|s| {
        let s = s.borrow();
        s.caps.as_ref().map(|caps| {
            (
                caps.actions,
                caps.body_markup,
                s.active.get(&request.id).map_or(0, |v| v.server),
            )
        })
    });
    let Some((actions, markup, replace)) = info else {
        sink.complete(Status::Unavailable);
        return;
    };
    if !valid_actions(&request.actions)
        || (!actions && !request.actions.is_empty())
        || request.delay_ms != 0
    {
        sink.complete(Status::Unsupported);
        return;
    }
    let app = to_c(&request.app_name);
    let title = to_c(&request.title);
    let image = if let Some(path) = request.attachments.first() {
        let path = to_c(path);
        let filename = g_filename_from_utf8(path.as_ptr(), -1, null_mut(), null_mut(), null_mut());
        if filename.is_null() || g_path_is_absolute(filename) == 0 {
            if !filename.is_null() {
                g_free(filename.cast());
            }
            sink.complete(Status::Failed);
            return;
        }
        let uri = g_filename_to_uri(filename, null(), null_mut());
        g_free(filename.cast());
        if uri.is_null() {
            sink.complete(Status::Failed);
            return;
        }
        let result = CStr::from_ptr(uri).to_owned();
        g_free(uri.cast());
        Some(result)
    } else {
        None
    };
    let body = if request.subtitle.is_empty() {
        request.body.clone()
    } else if request.body.is_empty() {
        request.subtitle.clone()
    } else {
        format!("{}\n{}", request.subtitle, request.body)
    };
    let body = to_c(&body);
    let escaped = if markup {
        g_markup_escape_text(body.as_ptr(), -1)
    } else {
        null_mut()
    };
    let body_ptr = if escaped.is_null() {
        body.as_ptr()
    } else {
        escaped
    };
    let mut action_builder: GVariantBuilder = std::mem::zeroed();
    let mut hint_builder: GVariantBuilder = std::mem::zeroed();
    g_variant_builder_init(&mut action_builder, c"as".as_ptr().cast());
    g_variant_builder_init(&mut hint_builder, c"a{sv}".as_ptr().cast());
    if actions {
        g_variant_builder_add(&mut action_builder, c"s".as_ptr(), c"default".as_ptr());
        g_variant_builder_add(&mut action_builder, c"s".as_ptr(), c"Open".as_ptr());
        for action in &request.actions {
            let id = to_c(&action.id);
            let title = to_c(&action.title);
            g_variant_builder_add(&mut action_builder, c"s".as_ptr(), id.as_ptr());
            g_variant_builder_add(&mut action_builder, c"s".as_ptr(), title.as_ptr());
        }
    }
    g_variant_builder_add(
        &mut hint_builder,
        c"{sv}".as_ptr(),
        c"urgency".as_ptr(),
        g_variant_new_byte(urgency(request.priority)),
    );
    if !request.app_id.is_empty() {
        let value = to_c(&request.app_id);
        g_variant_builder_add(
            &mut hint_builder,
            c"{sv}".as_ptr(),
            c"desktop-entry".as_ptr(),
            g_variant_new_string(value.as_ptr()),
        );
    }
    if request.silent {
        g_variant_builder_add(
            &mut hint_builder,
            c"{sv}".as_ptr(),
            c"suppress-sound".as_ptr(),
            g_variant_new_boolean(1),
        );
    } else if !request.sound.is_empty() {
        let value = to_c(&request.sound);
        g_variant_builder_add(
            &mut hint_builder,
            c"{sv}".as_ptr(),
            c"sound-name".as_ptr(),
            g_variant_new_string(value.as_ptr()),
        );
    }
    if let Some(path) = image.as_ref() {
        g_variant_builder_add(
            &mut hint_builder,
            c"{sv}".as_ptr(),
            c"image-path".as_ptr(),
            g_variant_new_string(path.as_ptr()),
        );
    }
    if !request.group.is_empty() {
        let group = to_c(&format!("{}.{}", request.app_id, request.group));
        g_variant_builder_add(
            &mut hint_builder,
            c"{sv}".as_ptr(),
            c"x-canonical-private-synchronous".as_ptr(),
            g_variant_new_string(group.as_ptr()),
        );
    }
    let params = g_variant_new(
        c"(susssasa{sv}i)".as_ptr(),
        app.as_ptr(),
        replace,
        c"".as_ptr(),
        title.as_ptr(),
        body_ptr,
        &mut action_builder,
        &mut hint_builder,
        -1i32,
    );
    if !escaped.is_null() {
        g_free(escaped.cast());
    }
    call_pending(
        Pending {
            sink,
            kind: PendingKind::Show { request },
        },
        c"Notify",
        params,
        c"(u)",
    );
}
unsafe extern "C" fn operation_done(
    source: *mut GObject,
    result: *mut GAsyncResult,
    context: gpointer,
) {
    let call = Box::from_raw(context.cast::<Call>());
    let reply = finish_call(source, result);
    let pending = STATE.with(|s| {
        let mut s = s.borrow_mut();
        if s.generation != call.generation {
            return None;
        }
        s.pending.remove(&call.token)
    });
    let Some(pending) = pending else {
        if let Some(reply) = reply {
            g_variant_unref(reply);
        }
        return;
    };
    let accepted = reply.is_some();
    match pending.kind {
        PendingKind::Show { request } => {
            let mut server = 0u32;
            if let Some(reply) = reply {
                g_variant_get(reply, c"(u)".as_ptr(), &mut server);
                g_variant_unref(reply);
            }
            if !accepted || server == 0 {
                pending.sink.complete(Status::Failed);
                return;
            }
            let actions = request.actions.iter().map(|a| a.id.clone()).collect();
            let retired = insert_active(
                request.id,
                Active {
                    server,
                    sink: pending.sink,
                    actions,
                },
            );
            pending.sink.complete(Status::Accepted);
            retire_all(retired);
        }
        PendingKind::Remove { id, server } => {
            if let Some(reply) = reply {
                g_variant_unref(reply);
            }
            let (already_closed, retired) = close_active(&id, server, accepted);
            if let Some(sink) = retired {
                sink.retire(&id);
            }
            pending.sink.complete(if accepted || already_closed {
                Status::Accepted
            } else {
                Status::Failed
            });
        }
        PendingKind::Clear {
            mut remaining,
            current: (id, server),
        } => {
            if let Some(reply) = reply {
                g_variant_unref(reply);
            }
            let (already_closed, retired) = close_active(&id, server, accepted);
            if let Some(sink) = retired {
                sink.retire(&id);
            }
            if !STATE.with(|state| state.borrow().generation == call.generation) {
                pending.sink.complete(Status::Unavailable);
                return;
            }
            if !accepted && !already_closed {
                pending.sink.complete(Status::Failed);
                return;
            }
            loop {
                let Some((id, server)) = remaining.pop_front() else {
                    pending.sink.complete(Status::Accepted);
                    return;
                };
                let still_active = STATE.with(|s| {
                    s.borrow()
                        .active
                        .get(&id)
                        .is_some_and(|v| v.server == server)
                });
                if still_active {
                    call_close(
                        pending.sink,
                        PendingKind::Clear {
                            remaining,
                            current: (id, server),
                        },
                        server,
                    );
                    return;
                }
            }
        }
    }
}
unsafe fn dispatch_ready(request: Request, sink: Sink) {
    if request.op != Operation::Shutdown
        && request.op != Operation::Unregister
        && !STATE.with(|s| {
            let s = s.borrow();
            s.owner.is_some() && s.caps.is_some() && !s.unavailable
        })
    {
        sink.complete(Status::Unavailable);
        return;
    }
    match request.op {
        Operation::Status | Operation::Authorize => sink.complete(Status::Allowed),
        Operation::Register => {
            let supported = STATE.with(|s| s.borrow().caps.as_ref().is_some_and(|c| c.actions));
            sink.complete(
                if !valid_actions(&request.actions) || (!supported && !request.actions.is_empty()) {
                    Status::Unsupported
                } else {
                    Status::Accepted
                },
            );
        }
        Operation::Unregister => sink.complete(Status::Accepted),
        Operation::Show => show(request, sink),
        Operation::Remove => {
            let server = STATE.with(|s| s.borrow().active.get(&request.id).map(|a| a.server));
            if let Some(server) = server {
                call_close(
                    sink,
                    PendingKind::Remove {
                        id: request.id,
                        server,
                    },
                    server,
                );
            } else {
                sink.complete(Status::Accepted);
            }
        }
        Operation::Clear => {
            let mut remaining = STATE.with(|s| {
                s.borrow()
                    .active
                    .iter()
                    .map(|(id, v)| (id.clone(), v.server))
                    .collect::<VecDeque<_>>()
            });
            if let Some((id, server)) = remaining.pop_front() {
                call_close(
                    sink,
                    PendingKind::Clear {
                        remaining,
                        current: (id, server),
                    },
                    server,
                );
            } else {
                sink.complete(Status::Accepted);
            }
        }
        Operation::Shutdown => {
            let (waiting, retired) = shutdown_inner();
            retire_all(retired);
            for waiting in waiting {
                waiting.complete(Status::Unavailable);
            }
            sink.complete(Status::Accepted);
        }
    }
}
pub(super) fn dispatch(request: Request, sink: Sink) {
    unsafe {
        if request.op == Operation::Shutdown {
            dispatch_ready(request, sink);
            return;
        }
        if request.op == Operation::Unregister {
            sink.complete(Status::Accepted);
            return;
        }
        if !initialize() {
            sink.complete(Status::Unavailable);
            return;
        }
        let (ready, unavailable) = STATE.with(|s| {
            let s = s.borrow();
            (s.owner.is_some() && s.caps.is_some(), s.unavailable)
        });
        if ready {
            dispatch_ready(request, sink);
        } else if unavailable {
            sink.complete(Status::Unavailable);
        } else {
            STATE.with(|s| s.borrow_mut().waiting.push((request, sink)));
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};
    static EVENTS: AtomicUsize = AtomicUsize::new(0);
    thread_local! { static RECORDED: RefCell<Vec<(i64, String, String)>> = const { RefCell::new(Vec::new()) }; }
    unsafe extern "C" fn track(
        ticket: i64,
        status: i32,
        id: *const c_char,
        action: *const c_char,
        _: *const c_char,
    ) {
        // Retirement and response callbacks are allowed to reenter the backend.
        STATE.with(|state| drop(state.borrow_mut()));
        if status == -1 {
            let id = CStr::from_ptr(id).to_string_lossy().into_owned();
            let action = CStr::from_ptr(action).to_string_lossy().into_owned();
            RECORDED.with(|items| items.borrow_mut().push((ticket, id, action)));
        }
    }
    fn active(server: u32, ticket: i64) -> Active {
        Active {
            server,
            sink: Sink {
                ticket,
                callback: track,
            },
            actions: HashSet::new(),
        }
    }
    unsafe extern "C" fn record(
        _: i64,
        status: i32,
        _: *const c_char,
        _: *const c_char,
        _: *const c_char,
    ) {
        // A callback may reenter the host; this also checks that no state borrow survives it.
        STATE.with(|state| drop(state.borrow_mut()));
        if status == -1 {
            EVENTS.fetch_add(1, Ordering::SeqCst);
        }
    }
    fn action(id: &str, reply: bool) -> Action {
        Action {
            id: id.into(),
            title: "Run".into(),
            destructive: false,
            reply,
            placeholder: String::new(),
        }
    }
    #[test]
    fn rejects_text_reply_and_reserved_identifiers() {
        assert!(valid_actions(&[action("run", false)]));
        assert!(!valid_actions(&[action("run", true)]));
        assert!(!valid_actions(&[action("default", false)]));
        assert!(!valid_actions(&[action("dismiss", false)]));
    }
    #[test]
    fn urgency_follows_freedesktop_levels() {
        assert_eq!(
            [urgency(0), urgency(1), urgency(2), urgency(3)],
            [0, 1, 2, 2]
        );
    }
    #[test]
    fn signals_require_current_owner_generation_and_registered_action() {
        EVENTS.store(0, Ordering::SeqCst);
        STATE.with(|state| {
            let mut state = state.borrow_mut();
            state.generation = 17;
            state.owner = Some(to_c(":1.23"));
            state.active.insert(
                "note".into(),
                Active {
                    server: 42,
                    sink: Sink {
                        ticket: 1,
                        callback: record,
                    },
                    actions: ["run".to_string()].into_iter().collect(),
                },
            );
        });
        unsafe {
            let params =
                g_variant_ref_sink(g_variant_new(c"(us)".as_ptr(), 42u32, c"run".as_ptr()));
            signal(
                null_mut(),
                c":1.99".as_ptr(),
                null(),
                null(),
                c"ActionInvoked".as_ptr(),
                params,
                17usize as gpointer,
            );
            signal(
                null_mut(),
                c":1.23".as_ptr(),
                null(),
                null(),
                c"ActionInvoked".as_ptr(),
                params,
                18usize as gpointer,
            );
            assert_eq!(EVENTS.load(Ordering::SeqCst), 0);
            signal(
                null_mut(),
                c":1.23".as_ptr(),
                null(),
                null(),
                c"ActionInvoked".as_ptr(),
                params,
                17usize as gpointer,
            );
            assert_eq!(EVENTS.load(Ordering::SeqCst), 1);
            g_variant_unref(params);
            let other =
                g_variant_ref_sink(g_variant_new(c"(us)".as_ptr(), 42u32, c"unknown".as_ptr()));
            signal(
                null_mut(),
                c":1.23".as_ptr(),
                null(),
                null(),
                c"ActionInvoked".as_ptr(),
                other,
                17usize as gpointer,
            );
            g_variant_unref(other);
            assert_eq!(EVENTS.load(Ordering::SeqCst), 1);
        }
        STATE.with(|state| *state.borrow_mut() = State::default());
    }
    #[test]
    fn notification_closed_retires_silently_except_user_dismissal() {
        RECORDED.with(|items| items.borrow_mut().clear());
        STATE.with(|state| {
            let mut state = state.borrow_mut();
            state.generation = 21;
            state.owner = Some(to_c(":1.23"));
            for reason in 1..=4 {
                state
                    .active
                    .insert(format!("n{reason}"), active(reason, reason as i64));
            }
        });
        unsafe {
            for reason in 1..=4 {
                let params = g_variant_ref_sink(g_variant_new(c"(uu)".as_ptr(), reason, reason));
                signal(
                    null_mut(),
                    c":1.23".as_ptr(),
                    null(),
                    null(),
                    c"NotificationClosed".as_ptr(),
                    params,
                    21usize as gpointer,
                );
                g_variant_unref(params);
            }
        }
        RECORDED.with(|items| {
            assert_eq!(
                *items.borrow(),
                vec![
                    (1, "n1".into(), "".into()),
                    (2, "n2".into(), "dismiss".into()),
                    (3, "n3".into(), "".into()),
                    (4, "n4".into(), "".into()),
                ]
            )
        });
        STATE.with(|state| {
            assert!(state.borrow().active.is_empty());
            *state.borrow_mut() = State::default();
        });
    }
    #[test]
    fn server_id_reuse_retires_only_the_obsolete_app_id() {
        RECORDED.with(|items| items.borrow_mut().clear());
        STATE.with(|state| {
            state
                .borrow_mut()
                .active
                .insert("old".into(), active(42, 1));
        });
        retire_all(insert_active("new".into(), active(42, 2)));
        retire_all(insert_active("new".into(), active(42, 3)));
        RECORDED.with(|items| assert_eq!(*items.borrow(), vec![(1, "old".into(), "".into())]));
        STATE.with(|state| {
            assert_eq!(state.borrow().active.get("new").unwrap().sink.ticket, 3);
            *state.borrow_mut() = State::default();
        });
    }
    #[test]
    fn partial_clear_retires_successfully_closed_entries() {
        RECORDED.with(|items| items.borrow_mut().clear());
        STATE.with(|state| {
            state
                .borrow_mut()
                .active
                .insert("closed".into(), active(1, 10));
            state
                .borrow_mut()
                .active
                .insert("failed".into(), active(2, 20));
        });
        let (_, closed) = close_active("closed", 1, true);
        if let Some(sink) = closed {
            sink.retire("closed");
        }
        let (already_closed, failed) = close_active("failed", 2, false);
        assert!(!already_closed && failed.is_none());
        RECORDED.with(|items| assert_eq!(*items.borrow(), vec![(10, "closed".into(), "".into())]));
        STATE.with(|state| {
            assert!(state.borrow().active.contains_key("failed"));
            *state.borrow_mut() = State::default();
        });
    }
    #[test]
    fn shutdown_retires_tracked_notifications_without_a_dismissal() {
        RECORDED.with(|items| items.borrow_mut().clear());
        STATE.with(|state| {
            state
                .borrow_mut()
                .active
                .insert("note".into(), active(4, 5));
        });
        let (pending, retired) = unsafe { shutdown_inner() };
        assert!(pending.is_empty());
        retire_all(retired);
        RECORDED.with(|items| assert_eq!(*items.borrow(), vec![(5, "note".into(), "".into())]));
    }
    #[test]
    fn daemon_change_retires_every_active_ticket_without_a_dismissal() {
        RECORDED.with(|items| items.borrow_mut().clear());
        let retired = STATE.with(|state| {
            let mut state = state.borrow_mut();
            state.active.insert("first".into(), active(1, 10));
            state.active.insert("second".into(), active(2, 20));
            take_active(&mut state)
        });
        retire_all(retired);
        RECORDED.with(|items| {
            let mut items = items.borrow().clone();
            items.sort();
            assert_eq!(
                items,
                vec![
                    (10, "first".into(), "".into()),
                    (20, "second".into(), "".into())
                ]
            );
        });
        STATE.with(|state| {
            assert!(state.borrow().active.is_empty());
            *state.borrow_mut() = State::default();
        });
    }
}
