//! Opt-in UserNotifications backend. The notification center is never touched
//! until a real application bundle has been established.
use super::*;
use block2::{DynBlock, RcBlock};
use objc2::{
    class, msg_send,
    runtime::{AnyClass, AnyObject, AnyProtocol, Bool, ClassBuilder, Sel},
    sel,
};
use objc2_foundation::NSString;
use std::{
    collections::HashMap,
    ffi::CStr,
    ptr,
    sync::{Mutex, OnceLock},
};

#[link(name = "UserNotifications", kind = "framework")]
extern "C" {
    static UNNotificationDefaultActionIdentifier: *mut AnyObject;
    static UNNotificationDismissActionIdentifier: *mut AnyObject;
}
// Objective-C objects crossing to the main queue must also be released if a
// queued block is discarded without running.
struct HeldObject(usize);
impl Drop for HeldObject {
    fn drop(&mut self) {
        unsafe { objc_release(self.0 as *mut AnyObject) }
    }
}
#[link(name = "objc")]
extern "C" {
    fn objc_retain(value: *mut AnyObject) -> *mut AnyObject;
    fn objc_release(value: *mut AnyObject);
}

#[derive(Default)]
struct State {
    delegate: usize,
    next: u64,
    pending: HashMap<u64, Sink>,
    routes: HashMap<String, Vec<Route>>,
}
#[derive(Clone)]
struct Route {
    sink: Sink,
    id: String,
    generation: String,
    token: u64,
}
fn take_route(
    routes: &mut HashMap<String, Vec<Route>>,
    key: &str,
    generation: &str,
) -> Option<Route> {
    let entries = routes.get_mut(key)?;
    let index = entries
        .iter()
        .position(|route| route.generation == generation)?;
    let route = entries.remove(index);
    if entries.is_empty() {
        routes.remove(key);
    }
    Some(route)
}
fn state() -> &'static Mutex<State> {
    static STATE: OnceLock<Mutex<State>> = OnceLock::new();
    STATE.get_or_init(|| Mutex::new(State::default()))
}
fn pending(sink: Sink) -> u64 {
    let mut s = state().lock().unwrap();
    s.next = s.next.wrapping_add(1).max(1);
    let id = s.next;
    s.pending.insert(id, sink);
    id
}
fn finish(id: u64, status: Status) {
    // Serialize completion with Shutdown on the UI thread, so a callback
    // already queued by the OS cannot outlive the managed callback lifetime.
    dispatch2::DispatchQueue::main().exec_async(move || {
        let sink = state().lock().unwrap().pending.remove(&id);
        if let Some(sink) = sink {
            sink.complete(status);
        }
    });
}
fn prefix(app: &str) -> String {
    format!(
        "sharpite.{}.",
        app.as_bytes()
            .iter()
            .map(|b| format!("{b:02x}"))
            .collect::<String>()
    )
}
fn ident(app: &str, id: &str) -> String {
    format!("{}{id}", prefix(app))
}
fn category(app: &str, id: &str) -> String {
    format!("{}category.{id}", prefix(app))
}
unsafe fn text(obj: *mut AnyObject) -> String {
    if obj.is_null() {
        return String::new();
    }
    let p: *const std::ffi::c_char = msg_send![obj, UTF8String];
    if p.is_null() {
        String::new()
    } else {
        CStr::from_ptr(p).to_string_lossy().into_owned()
    }
}
unsafe fn bundle_available() -> bool {
    let bundle: *mut AnyObject = msg_send![class!(NSBundle), mainBundle];
    let id: *mut AnyObject = msg_send![bundle, bundleIdentifier];
    let url: *mut AnyObject = msg_send![bundle, bundleURL];
    if id.is_null() || url.is_null() {
        return false;
    }
    let ext: *mut AnyObject = msg_send![url, pathExtension];
    !text(id).is_empty() && text(ext).eq_ignore_ascii_case("app")
}
unsafe fn notification_center() -> *mut AnyObject {
    msg_send![class!(UNUserNotificationCenter), currentNotificationCenter]
}
unsafe fn responds(obj: *mut AnyObject, selector: Sel) -> bool {
    if obj.is_null() {
        false
    } else {
        let b: Bool = msg_send![obj, respondsToSelector: selector];
        b.as_bool()
    }
}
unsafe extern "C-unwind" fn response(
    _: &AnyObject,
    _: Sel,
    _: *mut AnyObject,
    response: *mut AnyObject,
    completion: &DynBlock<dyn Fn()>,
) {
    let notification: *mut AnyObject = msg_send![response, notification];
    let request: *mut AnyObject = msg_send![notification, request];
    let ident_obj: *mut AnyObject = msg_send![request, identifier];
    let action_obj: *mut AnyObject = msg_send![response, actionIdentifier];
    let key = text(ident_obj);
    let content: *mut AnyObject = msg_send![request, content];
    let info: *mut AnyObject = msg_send![content, userInfo];
    let generation_key = NSString::from_str("sharpite.notification.generation");
    let generation_obj: *mut AnyObject = msg_send![info, objectForKey: &*generation_key];
    let generation = if generation_obj.is_null() || !responds(generation_obj, sel!(UTF8String)) {
        String::new()
    } else {
        text(generation_obj)
    };
    let is_default: Bool =
        msg_send![action_obj, isEqualToString: UNNotificationDefaultActionIdentifier];
    let is_dismiss: Bool =
        msg_send![action_obj, isEqualToString: UNNotificationDismissActionIdentifier];
    let action = if is_default.as_bool() {
        "default".to_owned()
    } else if is_dismiss.as_bool() {
        "dismiss".to_owned()
    } else {
        text(action_obj)
    };
    let reply = if responds(response, sel!(userText)) {
        let v: *mut AnyObject = msg_send![response, userText];
        text(v)
    } else {
        String::new()
    };
    completion.call(());
    dispatch2::DispatchQueue::main().exec_async(move || {
        let route = take_route(&mut state().lock().unwrap().routes, &key, &generation);
        if let Some(Route { sink, id, .. }) = route {
            sink.action(&id, &action, &reply);
        }
    });
}
unsafe extern "C-unwind" fn foreground(
    _: &AnyObject,
    _: Sel,
    _: *mut AnyObject,
    _: *mut AnyObject,
    completion: &DynBlock<dyn Fn(usize)>,
) {
    completion.call((1 | 2 | 4,));
}
fn delegate_class() -> &'static AnyClass {
    static CLASS: OnceLock<&'static AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut b = ClassBuilder::new(c"SharpiteNotificationDelegate", class!(NSObject)).unwrap();
        if let Some(p) = AnyProtocol::get(c"UNUserNotificationCenterDelegate") {
            b.add_protocol(p);
        }
        unsafe {
            b.add_method(
                sel!(userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:),
                response as unsafe extern "C-unwind" fn(_, _, _, _, _),
            );
            b.add_method(
                sel!(userNotificationCenter:willPresentNotification:withCompletionHandler:),
                foreground as unsafe extern "C-unwind" fn(_, _, _, _, _),
            );
        }
        b.register()
    })
}
unsafe fn own_delegate(center: *mut AnyObject) -> bool {
    let current: *mut AnyObject = msg_send![center, delegate];
    let own = state().lock().unwrap().delegate as *mut AnyObject;
    if !current.is_null() && current != own {
        return false;
    }
    if own.is_null() {
        let delegate: *mut AnyObject = msg_send![delegate_class(), new];
        state().lock().unwrap().delegate = delegate as usize;
        let _: () = msg_send![center, setDelegate: delegate];
    } else if current.is_null() {
        let _: () = msg_send![center, setDelegate: own];
    }
    true
}
unsafe fn status(center: *mut AnyObject, sink: Sink) {
    let token = pending(sink);
    let callback = RcBlock::new(move |settings: *mut AnyObject| {
        let result = if settings.is_null() {
            Status::Failed
        } else {
            let value: isize = msg_send![settings, authorizationStatus];
            match value {
                0 => Status::Undetermined,
                1 => Status::Denied,
                2..=4 => Status::Allowed,
                _ => Status::Failed,
            }
        };
        finish(token, result);
    });
    let _: () = msg_send![center, getNotificationSettingsWithCompletionHandler: &*callback];
}
unsafe fn array() -> *mut AnyObject {
    msg_send![class!(NSMutableArray), array]
}
unsafe fn add(array: *mut AnyObject, item: *mut AnyObject) {
    let _: () = msg_send![array, addObject: item];
}
unsafe fn register(center: *mut AnyObject, request: Request, sink: Sink) {
    let token = pending(sink);
    let callback = RcBlock::new(move |categories: *mut AnyObject| {
        if !state().lock().unwrap().pending.contains_key(&token) {
            return;
        }
        if categories.is_null() {
            finish(token, Status::Failed);
            return;
        }
        let categories = HeldObject(objc_retain(categories) as usize);
        let request = request.clone();
        dispatch2::DispatchQueue::main().exec_async(move || {
            let categories = categories;
            if !state().lock().unwrap().pending.contains_key(&token) {
                return;
            }
            let current: *mut AnyObject = msg_send![categories.0 as *mut AnyObject, mutableCopy];
            if current.is_null() {
                finish(token, Status::Failed);
                return;
            }
            let category_id = NSString::from_str(&category(&request.app_id, &request.category));
            let all: *mut AnyObject = msg_send![current, allObjects];
            let count: usize = msg_send![all, count];
            for i in 0..count {
                let item: *mut AnyObject = msg_send![all, objectAtIndex: i];
                let id: *mut AnyObject = msg_send![item, identifier];
                let same: Bool = msg_send![id, isEqualToString: &*category_id];
                if same.as_bool() {
                    let _: () = msg_send![current, removeObject: item];
                }
            }
            if request.op == Operation::Register {
                let actions = array();
                for action in &request.actions {
                    let id = NSString::from_str(&action.id);
                    let title = NSString::from_str(&action.title);
                    let options: usize = if action.destructive { 2 } else { 0 };
                    let value: *mut AnyObject = if action.reply {
                        let placeholder = NSString::from_str(&action.placeholder);
                        let button = NSString::from_str("Send");
                        msg_send![class!(UNTextInputNotificationAction), actionWithIdentifier: &*id, title: &*title, options: options, textInputButtonTitle: &*button, textInputPlaceholder: &*placeholder]
                    } else {
                        msg_send![class!(UNNotificationAction), actionWithIdentifier: &*id, title: &*title, options: options]
                    };
                    if value.is_null() {
                        objc_release(current);
                        finish(token, Status::Unsupported);
                        return;
                    }
                    add(actions, value);
                }
                let intents = array();
                let value: *mut AnyObject = msg_send![class!(UNNotificationCategory), categoryWithIdentifier: &*category_id, actions: actions, intentIdentifiers: intents, options: 1usize];
                if value.is_null() {
                    objc_release(current);
                    finish(token, Status::Failed);
                    return;
                }
                let _: () = msg_send![current, addObject: value];
            }
            let center = notification_center();
            let _: () = msg_send![center, setNotificationCategories: current];
            objc_release(current);
            finish(token, Status::Accepted);
        });
    });
    let _: () = msg_send![center, getNotificationCategoriesWithCompletionHandler: &*callback];
}
struct Staged {
    dir: std::path::PathBuf,
    files: Vec<std::path::PathBuf>,
}
impl Drop for Staged {
    fn drop(&mut self) {
        for f in &self.files {
            let _ = std::fs::remove_file(f);
        }
        let _ = std::fs::remove_dir(&self.dir);
    }
}
fn stage(paths: &[String]) -> std::io::Result<Option<Staged>> {
    use std::{
        os::unix::fs::DirBuilderExt,
        sync::atomic::{AtomicU64, Ordering},
    };
    if paths.is_empty() {
        return Ok(None);
    }
    static NEXT: AtomicU64 = AtomicU64::new(1);
    let mut created = None;
    for _ in 0..32 {
        let dir = std::env::temp_dir().join(format!(
            "sharpite-notification-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)
        ));
        match std::fs::DirBuilder::new().mode(0o700).create(&dir) {
            Ok(()) => {
                created = Some(dir);
                break;
            }
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => continue,
            Err(e) => return Err(e),
        }
    }
    let dir = created.ok_or_else(|| {
        std::io::Error::new(
            std::io::ErrorKind::AlreadyExists,
            "staging directory unavailable",
        )
    })?;
    let mut staged = Staged {
        dir,
        files: Vec::new(),
    };
    for (i, path) in paths.iter().enumerate() {
        let ext = std::path::Path::new(path)
            .extension()
            .and_then(|v| v.to_str())
            .filter(|v| v.len() <= 16 && v.bytes().all(|c| c.is_ascii_alphanumeric()))
            .unwrap_or("");
        let name = if ext.is_empty() {
            i.to_string()
        } else {
            format!("{i}.{ext}")
        };
        let dest = staged.dir.join(name);
        staged.files.push(dest.clone());
        let mut input = std::fs::File::open(path)?;
        if !input.metadata()?.is_file() {
            return Err(std::io::Error::new(
                std::io::ErrorKind::InvalidInput,
                "attachment is not a file",
            ));
        }
        let mut output = std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(dest)?;
        std::io::copy(&mut input, &mut output)?;
    }
    Ok(Some(staged))
}
unsafe fn show(center: *mut AnyObject, request: Request, sink: Sink, token: u64) {
    if !state().lock().unwrap().pending.contains_key(&token) {
        return;
    }
    if request.priority == 3 {
        finish(token, Status::Unsupported);
        return;
    }
    if !own_delegate(center) {
        finish(token, Status::Unsupported);
        return;
    }
    let staged = match stage(&request.attachments) {
        Ok(v) => v,
        Err(_) => {
            finish(token, Status::Failed);
            return;
        }
    };
    let content: *mut AnyObject = msg_send![class!(UNMutableNotificationContent), new];
    let uuid: *mut AnyObject = msg_send![class!(NSUUID), UUID];
    let uuid_string: *mut AnyObject = msg_send![uuid, UUIDString];
    let generation = text(uuid_string);
    if generation.is_empty() {
        objc_release(content);
        finish(token, Status::Failed);
        return;
    }
    let info: *mut AnyObject = msg_send![class!(NSMutableDictionary), dictionary];
    let generation_key = NSString::from_str("sharpite.notification.generation");
    let _: () = msg_send![info, setObject: uuid_string, forKey: &*generation_key];
    let _: () = msg_send![content, setUserInfo: info];
    let title = NSString::from_str(&request.title);
    let body = NSString::from_str(&request.body);
    let subtitle = NSString::from_str(&request.subtitle);
    let _: () = msg_send![content, setTitle: &*title];
    let _: () = msg_send![content, setBody: &*body];
    let _: () = msg_send![content, setSubtitle: &*subtitle];
    if !request.category.is_empty() {
        let v = NSString::from_str(&category(&request.app_id, &request.category));
        let _: () = msg_send![content, setCategoryIdentifier: &*v];
    }
    if !request.group.is_empty() {
        let v = NSString::from_str(&request.group);
        let _: () = msg_send![content, setThreadIdentifier: &*v];
    }
    if request.priority != 1 {
        if !responds(content, sel!(setInterruptionLevel:)) {
            objc_release(content);
            finish(token, Status::Unsupported);
            return;
        }
        let level: isize = if request.priority == 0 { 0 } else { 2 };
        let _: () = msg_send![content, setInterruptionLevel: level];
    }
    if !request.silent {
        let sound: *mut AnyObject = if request.sound.is_empty() {
            msg_send![class!(UNNotificationSound), defaultSound]
        } else {
            let name = NSString::from_str(&request.sound);
            msg_send![class!(UNNotificationSound), soundNamed: &*name]
        };
        if sound.is_null() {
            objc_release(content);
            finish(token, Status::Failed);
            return;
        }
        let _: () = msg_send![content, setSound: sound];
    }
    if let Some(staged) = &staged {
        let attachments = array();
        for (i, path) in staged.files.iter().enumerate() {
            let path = NSString::from_str(&path.to_string_lossy());
            let url: *mut AnyObject = msg_send![class!(NSURL), fileURLWithPath: &*path];
            let id = NSString::from_str(&i.to_string());
            let mut error: *mut AnyObject = ptr::null_mut();
            let value: *mut AnyObject = msg_send![class!(UNNotificationAttachment), attachmentWithIdentifier: &*id, URL: url, options: ptr::null_mut::<AnyObject>(), error: &mut error];
            if value.is_null() || !error.is_null() {
                objc_release(content);
                finish(token, Status::Failed);
                return;
            }
            add(attachments, value);
        }
        let _: () = msg_send![content, setAttachments: attachments];
    }
    let identifier = ident(&request.app_id, &request.id);
    let id = NSString::from_str(&identifier);
    let trigger: *mut AnyObject = if request.delay_ms == 0 {
        ptr::null_mut()
    } else {
        msg_send![class!(UNTimeIntervalNotificationTrigger), triggerWithTimeInterval: (request.delay_ms as f64 / 1000.0).max(1.0), repeats: Bool::NO]
    };
    let notification: *mut AnyObject = msg_send![class!(UNNotificationRequest), requestWithIdentifier: &*id, content: content, trigger: trigger];
    objc_release(content);
    if notification.is_null() {
        finish(token, Status::Failed);
        return;
    }
    let route_key = identifier.clone();
    {
        let mut state = state().lock().unwrap();
        if !state.pending.contains_key(&token) {
            return;
        }
        state.routes.entry(identifier).or_default().push(Route {
            sink,
            id: request.id,
            generation: generation.clone(),
            token,
        });
    }
    let callback = RcBlock::new(move |error: *mut AnyObject| {
        let _keep_staged = &staged;
        {
            let mut s = state().lock().unwrap();
            if s.pending.contains_key(&token) {
                if error.is_null() {
                    if let Some(routes) = s.routes.get_mut(&route_key) {
                        if routes.iter().any(|route| route.token == token) {
                            routes.retain(|route| route.token >= token);
                        }
                    }
                } else {
                    take_route(&mut s.routes, &route_key, &generation);
                }
            }
        }
        finish(
            token,
            if error.is_null() {
                Status::Accepted
            } else {
                Status::Failed
            },
        );
    });
    let _: () =
        msg_send![center, addNotificationRequest: notification, withCompletionHandler: &*callback];
}
unsafe fn remove(center: *mut AnyObject, app: &str, id: &str) {
    let name = NSString::from_str(&ident(app, id));
    let values = array();
    add(values, &*name as *const NSString as *mut AnyObject);
    let _: () = msg_send![center, removePendingNotificationRequestsWithIdentifiers: values];
    let _: () = msg_send![center, removeDeliveredNotificationsWithIdentifiers: values];
    state().lock().unwrap().routes.remove(&ident(app, id));
}
unsafe fn clear(center: *mut AnyObject, app: String, sink: Sink) {
    let token = pending(sink);
    let remaining = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(2));
    for delivered in [false, true] {
        let prefix = prefix(&app);
        let remaining = remaining.clone();
        let callback = RcBlock::new(move |values: *mut AnyObject| {
            if !state().lock().unwrap().pending.contains_key(&token) {
                return;
            }
            if values.is_null() {
                finish(token, Status::Failed);
                return;
            }
            let ids = array();
            let count: usize = msg_send![values, count];
            for i in 0..count {
                let item: *mut AnyObject = msg_send![values, objectAtIndex: i];
                let request: *mut AnyObject = if delivered {
                    msg_send![item, request]
                } else {
                    item
                };
                let id: *mut AnyObject = msg_send![request, identifier];
                if text(id).starts_with(&prefix) {
                    add(ids, id);
                }
            }
            let ids = HeldObject(objc_retain(ids) as usize);
            let remaining = remaining.clone();
            dispatch2::DispatchQueue::main().exec_async(move || {
                let ids = ids;
                let active = state().lock().unwrap().pending.contains_key(&token);
                if active {
                    let c = notification_center();
                    if delivered {
                        let _: () = msg_send![c, removeDeliveredNotificationsWithIdentifiers: ids.0 as *mut AnyObject];
                    } else {
                        let _: () =
                            msg_send![c, removePendingNotificationRequestsWithIdentifiers: ids.0 as *mut AnyObject];
                    }
                    if remaining.fetch_sub(1, std::sync::atomic::Ordering::AcqRel) == 1 {
                        finish(token, Status::Accepted);
                    }
                }
            });
        });
        if delivered {
            let _: () =
                msg_send![center, getDeliveredNotificationsWithCompletionHandler: &*callback];
        } else {
            let _: () =
                msg_send![center, getPendingNotificationRequestsWithCompletionHandler: &*callback];
        }
    }
    state()
        .lock()
        .unwrap()
        .routes
        .retain(|key, _| !key.starts_with(&prefix(&app)));
}
pub(super) fn dispatch(request: Request, sink: Sink) {
    unsafe {
        if request.op == Operation::Shutdown {
            let (delegate, pending) = {
                let mut s = state().lock().unwrap();
                s.routes.clear();
                (
                    std::mem::take(&mut s.delegate),
                    s.pending.drain().map(|(_, v)| v).collect::<Vec<_>>(),
                )
            };
            if delegate != 0 && bundle_available() {
                let center = notification_center();
                let current: *mut AnyObject = msg_send![center, delegate];
                if current as usize == delegate {
                    let _: () = msg_send![center, setDelegate: ptr::null_mut::<AnyObject>()];
                }
                objc_release(delegate as *mut AnyObject);
            }
            for entry in pending {
                entry.complete(Status::Unavailable);
            }
            sink.complete(Status::Accepted);
            return;
        }
        if !bundle_available() {
            sink.complete(Status::Unavailable);
            return;
        }
        let center = notification_center();
        if center.is_null() {
            sink.complete(Status::Unavailable);
            return;
        }
        match request.op {
            Operation::Status => status(center, sink),
            Operation::Authorize => {
                let token = pending(sink);
                let callback = RcBlock::new(move |granted: Bool, error: *mut AnyObject| {
                    finish(
                        token,
                        if !error.is_null() {
                            Status::Failed
                        } else if granted.as_bool() {
                            Status::Allowed
                        } else {
                            Status::Denied
                        },
                    );
                });
                let _: () = msg_send![center, requestAuthorizationWithOptions: 7usize, completionHandler: &*callback];
            }
            Operation::Register | Operation::Unregister => {
                if !own_delegate(center) {
                    sink.complete(Status::Unsupported);
                } else {
                    register(center, request, sink);
                }
            }
            Operation::Show => {
                let token = pending(sink);
                let callback = RcBlock::new(move |settings: *mut AnyObject| {
                    if !state().lock().unwrap().pending.contains_key(&token) {
                        return;
                    }
                    let authorization: isize = if settings.is_null() {
                        -1
                    } else {
                        msg_send![settings, authorizationStatus]
                    };
                    match authorization {
                        2..=4 => {
                            let request = request.clone();
                            dispatch2::DispatchQueue::main().exec_async(move || {
                                let active = state().lock().unwrap().pending.contains_key(&token);
                                if active {
                                    show(notification_center(), request, sink, token);
                                }
                            });
                        }
                        0 => finish(token, Status::Undetermined),
                        1 => finish(token, Status::Denied),
                        _ => finish(token, Status::Failed),
                    }
                });
                let _: () =
                    msg_send![center, getNotificationSettingsWithCompletionHandler: &*callback];
            }
            Operation::Remove => {
                remove(center, &request.app_id, &request.id);
                sink.complete(Status::Accepted);
            }
            Operation::Clear => clear(center, request.app_id, sink),
            Operation::Shutdown => unreachable!(),
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    unsafe extern "C" fn noop(
        _: i64,
        _: i32,
        _: *const c_char,
        _: *const c_char,
        _: *const c_char,
    ) {
    }
    fn route(generation: &str, token: u64) -> Route {
        Route {
            sink: Sink {
                ticket: token as i64,
                callback: noop,
            },
            id: "same".into(),
            generation: generation.into(),
            token,
        }
    }
    #[test]
    fn identifiers_are_isolated_and_stable() {
        assert_ne!(prefix("a.b"), prefix("a"));
        assert_ne!(ident("a", "one"), ident("b", "one"));
        assert!(ident("a", "one").starts_with(&prefix("a")));
    }
    #[test]
    fn old_or_unknown_responses_do_not_consume_replacements() {
        let mut routes = HashMap::new();
        routes.insert("id".into(), vec![route("new-uuid", 2)]);
        assert!(take_route(&mut routes, "id", "old-uuid").is_none());
        assert!(take_route(&mut routes, "id", "").is_none());
        assert_eq!(take_route(&mut routes, "id", "new-uuid").unwrap().token, 2);
    }
    #[test]
    fn failed_replacement_keeps_previous_generation() {
        let mut routes = HashMap::new();
        routes.insert("id".into(), vec![route("old", 1), route("new", 2)]);
        assert!(take_route(&mut routes, "id", "new").is_some());
        assert_eq!(take_route(&mut routes, "id", "old").unwrap().token, 1);
        assert!(routes.is_empty());
    }
}
