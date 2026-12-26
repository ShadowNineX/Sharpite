//! Opt-in WinRT toast notifications for an already provisioned desktop AUMID.
use super::*;
use std::cell::Cell;
use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock};
use windows::core::{IInspectable, Interface, HSTRING};
use windows::Data::Xml::Dom::XmlDocument;
use windows::Foundation::Metadata::ApiInformation;
use windows::Foundation::{IPropertyValue, TypedEventHandler};
use windows::UI::Notifications::{
    NotificationSetting, ToastActivatedEventArgs, ToastDismissalReason, ToastDismissedEventArgs,
    ToastFailedEventArgs, ToastNotification, ToastNotificationHistory, ToastNotificationManager,
};

#[link(name = "combase", kind = "raw-dylib")]
unsafe extern "system" {
    fn RoInitialize(kind: u32) -> i32;
    fn RoUninitialize();
}
thread_local! { static INITIALIZED: Cell<bool> = const { Cell::new(false) }; }

fn initialize() -> bool {
    INITIALIZED.with(|initialized| {
        if initialized.get() {
            return true;
        }
        // The desktop dispatcher owns an STA; balance successful S_OK and S_FALSE at shutdown.
        if unsafe { RoInitialize(0) } < 0 {
            return false;
        }
        initialized.set(true);
        true
    })
}
fn uninitialize() {
    INITIALIZED.with(|initialized| {
        if initialized.replace(false) {
            unsafe { RoUninitialize() };
        }
    });
}

#[derive(Clone, Debug, Eq, Hash, PartialEq)]
struct Key {
    app: String,
    id: String,
    group: String,
}
struct Entry {
    toast: ToastNotification,
    sink: Sink,
    activated: i64,
    dismissed: i64,
    failed: i64,
    gate: Arc<Gate>,
    serial: u64,
}
enum Signal {
    Action { action: String, reply: String },
    Retire,
}
struct Delivery {
    enabled: bool,
    ready: bool,
    pending: Option<Signal>,
}
struct Gate {
    state: Mutex<Delivery>,
}
impl Gate {
    fn new() -> Self {
        Self {
            state: Mutex::new(Delivery {
                enabled: true,
                ready: false,
                pending: None,
            }),
        }
    }
    fn cancel(&self) {
        let mut s = self.state.lock().unwrap_or_else(|e| e.into_inner());
        s.enabled = false;
        s.pending = None;
    }
    fn event(&self, signal: Signal) -> Option<Signal> {
        let mut s = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if !s.enabled || s.pending.is_some() {
            return None;
        }
        if s.ready {
            s.enabled = false;
            Some(signal)
        } else {
            s.pending = Some(signal);
            None
        }
    }
    fn ready(&self) -> Option<Signal> {
        let mut s = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if !s.enabled {
            return None;
        }
        s.ready = true;
        let pending = s.pending.take();
        if pending.is_some() {
            s.enabled = false;
        }
        pending
    }
    fn fail(&self) -> Option<Signal> {
        let mut s = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if !s.enabled {
            return None;
        }
        if s.ready {
            s.enabled = false;
            Some(Signal::Retire)
        } else {
            // A failed render supersedes a gesture queued before Show completed.
            s.pending = Some(Signal::Retire);
            None
        }
    }
    fn active(&self) -> bool {
        self.state.lock().unwrap_or_else(|e| e.into_inner()).enabled
    }
}
static ENTRIES: OnceLock<Mutex<HashMap<Key, Entry>>> = OnceLock::new();
static SERIAL: AtomicU64 = AtomicU64::new(1);
static SHUTDOWN_EPOCH: AtomicU64 = AtomicU64::new(0);
fn entries() -> &'static Mutex<HashMap<Key, Entry>> {
    ENTRIES.get_or_init(|| Mutex::new(HashMap::new()))
}
fn take(key: &Key, serial: u64) -> Option<Entry> {
    let mut map = entries().lock().unwrap_or_else(|e| e.into_inner());
    if map.get(key).is_some_and(|entry| entry.serial == serial) {
        map.remove(key)
    } else {
        None
    }
}
fn revoke(entry: Entry, hide: bool, app: &str) {
    entry.gate.cancel();
    let _ = entry.toast.RemoveActivated(entry.activated);
    let _ = entry.toast.RemoveDismissed(entry.dismissed);
    let _ = entry.toast.RemoveFailed(entry.failed);
    if hide {
        if let Ok(notifier) =
            ToastNotificationManager::CreateToastNotifierWithId(&HSTRING::from(app))
        {
            let _ = notifier.Hide(&entry.toast);
        }
    }
}
fn deliver(key: &Key, serial: u64, sink: Sink, signal: Signal) {
    if let Some(entry) = take(key, serial) {
        revoke(entry, false, &key.app);
        match signal {
            Signal::Action { action, reply } => sink.action(&key.id, &action, &reply),
            Signal::Retire => sink.retire(&key.id),
        }
    }
}
fn take_entries(app: Option<&str>, id: Option<&str>, group: Option<&str>) -> Vec<(Key, Entry)> {
    {
        let mut map = entries().lock().unwrap_or_else(|e| e.into_inner());
        let keys: Vec<Key> = map
            .keys()
            .filter(|k| {
                app.is_none_or(|a| k.app == a)
                    && id.is_none_or(|i| k.id == i)
                    && group.is_none_or(|g| k.group == g)
            })
            .cloned()
            .collect();
        keys.into_iter()
            .filter_map(|key| {
                map.remove(&key).map(|entry| {
                    entry.gate.cancel();
                    (key, entry)
                })
            })
            .collect::<Vec<_>>()
    }
}
fn revoke_entries(removed: Vec<(Key, Entry)>, hide: bool, retire: bool) {
    for (key, entry) in removed {
        let sink = entry.sink;
        revoke(entry, hide, &key.app);
        if retire {
            sink.retire(&key.id);
        }
    }
}
fn shutdown_entries() {
    let removed = {
        let mut map = entries().lock().unwrap_or_else(|e| e.into_inner());
        SHUTDOWN_EPOCH.fetch_add(1, Ordering::Relaxed);
        map.drain()
            .map(|(key, entry)| {
                entry.gate.cancel();
                (key, entry)
            })
            .collect()
    };
    revoke_entries(removed, false, false);
}

fn escape(text: &str) -> Option<String> {
    let mut out = String::new();
    for c in text.chars() {
        if !(matches!(c, '\t' | '\n' | '\r')
            || ('\u{20}'..='\u{d7ff}').contains(&c)
            || ('\u{e000}'..='\u{fffd}').contains(&c)
            || ('\u{10000}'..='\u{10ffff}').contains(&c))
        {
            return None;
        }
        match c {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\'' => out.push_str("&apos;"),
            _ => out.push(c),
        }
    }
    Some(out)
}
fn image_uri(path: &str) -> Option<String> {
    let b = path.as_bytes();
    if b.len() < 3 || !b[0].is_ascii_alphabetic() || b[1] != b':' || !matches!(b[2], b'\\' | b'/') {
        return None;
    }
    let mut result = String::from("file:///");
    for &byte in b {
        match byte {
            b'\\' => result.push('/'),
            b'/' | b':' | b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                result.push(byte as char)
            }
            _ => {
                const HEX: &[u8] = b"0123456789ABCDEF";
                result.push('%');
                result.push(HEX[(byte >> 4) as usize] as char);
                result.push(HEX[(byte & 15) as usize] as char);
            }
        }
    }
    Some(result)
}
fn sound_uri(sound: &str) -> Option<&'static str> {
    match sound {
        "" | "default" => Some(""),
        "Default" | "Notification.Default" | "ms-winsoundevent:Notification.Default" => {
            Some("ms-winsoundevent:Notification.Default")
        }
        "IM" | "im" | "Notification.IM" | "ms-winsoundevent:Notification.IM" => {
            Some("ms-winsoundevent:Notification.IM")
        }
        "Mail" | "mail" | "Notification.Mail" | "ms-winsoundevent:Notification.Mail" => {
            Some("ms-winsoundevent:Notification.Mail")
        }
        "Reminder"
        | "reminder"
        | "Notification.Reminder"
        | "ms-winsoundevent:Notification.Reminder" => {
            Some("ms-winsoundevent:Notification.Reminder")
        }
        "SMS" | "sms" | "Notification.SMS" | "ms-winsoundevent:Notification.SMS" => {
            Some("ms-winsoundevent:Notification.SMS")
        }
        _ => None,
    }
}
fn xml(request: &Request) -> Result<String, Status> {
    if request.priority > 1
        || request.delay_ms != 0
        || request.attachments.len() > 1
        || request.actions.iter().any(|a| a.destructive)
    {
        return Err(Status::Unsupported);
    }
    let sound = sound_uri(&request.sound).ok_or(Status::Unsupported)?;
    let esc = |s: &str| escape(s).ok_or(Status::Failed);
    let mut result = format!(
        "<toast launch=\"default\"><visual><binding template=\"ToastGeneric\"><text>{}</text>",
        esc(&request.title)?
    );
    if !request.subtitle.is_empty() {
        result.push_str(&format!("<text>{}</text>", esc(&request.subtitle)?));
    }
    if !request.body.is_empty() {
        result.push_str(&format!("<text>{}</text>", esc(&request.body)?));
    }
    if let Some(path) = request.attachments.first() {
        let uri = image_uri(path).ok_or(Status::Unsupported)?;
        result.push_str(&format!("<image src=\"{}\"/>", esc(&uri)?));
    }
    result.push_str("</binding></visual>");
    if request.silent {
        result.push_str("<audio silent=\"true\"/>");
    } else if !sound.is_empty() {
        result.push_str(&format!("<audio src=\"{}\"/>", esc(sound)?));
    }
    if !request.actions.is_empty() {
        result.push_str("<actions>");
        if let Some(reply) = request.actions.iter().find(|action| action.reply) {
            result.push_str(&format!(
                "<input id=\"sharpite-reply\" type=\"text\" placeHolderContent=\"{}\"/>",
                esc(&reply.placeholder)?
            ));
        }
        for action in &request.actions {
            let hint = if action.reply {
                " hint-inputId=\"sharpite-reply\""
            } else {
                ""
            };
            result.push_str(&format!(
                "<action content=\"{}\" arguments=\"{}\" activationType=\"foreground\"{hint}/>",
                esc(&action.title)?,
                esc(&action.id)?
            ));
        }
        result.push_str("</actions>");
    }
    result.push_str("</toast>");
    Ok(result)
}
fn reply_supported() -> bool {
    ApiInformation::IsPropertyPresent(
        &HSTRING::from("Windows.UI.Notifications.ToastActivatedEventArgs"),
        &HSTRING::from("UserInput"),
    )
    .unwrap_or(false)
}
fn long_tags_supported() -> bool {
    ApiInformation::IsApiContractPresentByMajor(
        &HSTRING::from("Windows.Foundation.UniversalApiContract"),
        4,
    )
    .unwrap_or(false)
}
fn status(app: &str) -> Status {
    match ToastNotificationManager::CreateToastNotifierWithId(&HSTRING::from(app))
        .and_then(|n| n.Setting())
    {
        Ok(NotificationSetting::Enabled) => Status::Allowed,
        Ok(
            NotificationSetting::DisabledForApplication
            | NotificationSetting::DisabledForUser
            | NotificationSetting::DisabledByGroupPolicy
            | NotificationSetting::DisabledByManifest,
        ) => Status::Denied,
        Ok(_) => Status::Unavailable,
        Err(_) => Status::Unavailable,
    }
}

fn history_groups(
    history: &ToastNotificationHistory,
    app: &HSTRING,
    tag: &HSTRING,
) -> Result<Vec<HSTRING>, Status> {
    let items = history
        .GetHistoryWithId(app)
        .map_err(|_| Status::Unsupported)?;
    let count = items.Size().map_err(|_| Status::Failed)?;
    let mut groups = Vec::new();
    for i in 0..count {
        let item = items.GetAt(i).map_err(|_| Status::Failed)?;
        if item.Tag().map_err(|_| Status::Failed)? == *tag {
            let group = item.Group().map_err(|_| Status::Failed)?;
            if !groups.contains(&group) {
                groups.push(group);
            }
        }
    }
    Ok(groups)
}

fn show(request: &Request, sink: Sink) -> Result<(Key, u64, Arc<Gate>), Status> {
    let epoch = SHUTDOWN_EPOCH.load(Ordering::Relaxed);
    if (request.id.len() > 16 || request.group.len() > 16) && !long_tags_supported() {
        return Err(Status::Unsupported);
    }
    if request.actions.iter().any(|action| action.reply) && !reply_supported() {
        return Err(Status::Unsupported);
    }
    let content = xml(request)?;
    let document = XmlDocument::new().map_err(|_| Status::Unavailable)?;
    document
        .LoadXml(&HSTRING::from(content))
        .map_err(|_| Status::Failed)?;
    let toast =
        ToastNotification::CreateToastNotification(&document).map_err(|_| Status::Failed)?;
    toast
        .SetTag(&HSTRING::from(&request.id))
        .map_err(|_| Status::Failed)?;
    if !request.group.is_empty() {
        toast
            .SetGroup(&HSTRING::from(&request.group))
            .map_err(|_| Status::Failed)?;
    }
    if request.priority == 0 {
        toast
            .SetSuppressPopup(true)
            .map_err(|_| Status::Unsupported)?;
    }
    let notifier =
        ToastNotificationManager::CreateToastNotifierWithId(&HSTRING::from(&request.app_id))
            .map_err(|_| Status::Unavailable)?;
    let history = ToastNotificationManager::History().map_err(|_| Status::Unavailable)?;
    let app = HSTRING::from(&request.app_id);
    let tag = HSTRING::from(&request.id);
    let requested_group = HSTRING::from(&request.group);
    let stale_groups: Vec<_> = history_groups(&history, &app, &tag)?
        .into_iter()
        .filter(|group| *group != requested_group)
        .collect();
    let key = Key {
        app: request.app_id.clone(),
        id: request.id.clone(),
        group: request.group.clone(),
    };
    {
        let map = entries().lock().unwrap_or_else(|e| e.into_inner());
        if map.len() >= 1024 && !map.keys().any(|old| old.app == key.app && old.id == key.id) {
            return Err(Status::Failed);
        }
    }
    let serial = SERIAL.fetch_add(1, Ordering::Relaxed);
    let gate = Arc::new(Gate::new());
    let actions = request.actions.clone();
    let event_key = key.clone();
    let event_gate = gate.clone();
    let activated = toast
        .Activated(&TypedEventHandler::<ToastNotification, IInspectable>::new(
            move |_, argument| {
                let Some(argument) = argument.as_ref() else {
                    return Ok(());
                };
                let Ok(argument) = argument.cast::<ToastActivatedEventArgs>() else {
                    return Ok(());
                };
                let Ok(name) = argument.Arguments() else {
                    return Ok(());
                };
                let name = name.to_string_lossy();
                let reply = if name == "default" {
                    String::new()
                } else if let Some(action) = actions.iter().find(|action| action.id == name) {
                    if action.reply {
                        let Ok(input) = argument
                            .UserInput()
                            .and_then(|values| values.Lookup(&HSTRING::from("sharpite-reply")))
                        else {
                            return Ok(());
                        };
                        let Ok(value) = input
                            .cast::<IPropertyValue>()
                            .and_then(|value| value.GetString())
                        else {
                            return Ok(());
                        };
                        value.to_string_lossy()
                    } else {
                        String::new()
                    }
                } else {
                    return Ok(());
                };
                if let Some(signal) = event_gate.event(Signal::Action {
                    action: name,
                    reply,
                }) {
                    deliver(&event_key, serial, sink, signal);
                }
                Ok(())
            },
        ))
        .map_err(|_| Status::Failed)?;
    let event_key = key.clone();
    let event_gate = gate.clone();
    let dismissed = match toast.Dismissed(&TypedEventHandler::<
        ToastNotification,
        ToastDismissedEventArgs,
    >::new(move |_, args| {
        // A timed-out popup can remain actionable in Notification Center.
        if args.as_ref().and_then(|args| args.Reason().ok())
            != Some(ToastDismissalReason::UserCanceled)
        {
            return Ok(());
        }
        if let Some(signal) = event_gate.event(Signal::Action {
            action: "dismiss".into(),
            reply: String::new(),
        }) {
            deliver(&event_key, serial, sink, signal);
        }
        Ok(())
    })) {
        Ok(token) => token,
        Err(_) => {
            let _ = toast.RemoveActivated(activated);
            return Err(Status::Failed);
        }
    };
    let event_key = key.clone();
    let event_gate = gate.clone();
    let failed = match toast.Failed(
        &TypedEventHandler::<ToastNotification, ToastFailedEventArgs>::new(move |_, _| {
            if let Some(signal) = event_gate.fail() {
                deliver(&event_key, serial, sink, signal);
            }
            Ok(())
        }),
    ) {
        Ok(token) => token,
        Err(_) => {
            let _ = toast.RemoveActivated(activated);
            let _ = toast.RemoveDismissed(dismissed);
            return Err(Status::Failed);
        }
    };
    let mut entry = Some(Entry {
        toast: toast.clone(),
        sink,
        activated,
        dismissed,
        failed,
        gate: gate.clone(),
        serial,
    });
    if notifier.Show(&toast).is_err() {
        revoke(entry.take().unwrap(), false, &key.app);
        return Err(Status::Failed);
    }
    if !gate.active() || SHUTDOWN_EPOCH.load(Ordering::Relaxed) != epoch {
        revoke(entry.take().unwrap(), true, &key.app);
        return Err(Status::Failed);
    }
    for group in stale_groups {
        if history.RemoveGroupedTagWithId(&tag, &group, &app).is_err() {
            revoke(entry.take().unwrap(), true, &key.app);
            return Err(Status::Failed);
        }
    }
    let old = {
        let mut map = entries().lock().unwrap_or_else(|e| e.into_inner());
        if SHUTDOWN_EPOCH.load(Ordering::Relaxed) != epoch
            || !gate.active()
            || map
                .iter()
                .any(|(old, value)| old.app == key.app && old.id == key.id && value.serial > serial)
        {
            None
        } else {
            let keys: Vec<Key> = map
                .keys()
                .filter(|old| old.app == key.app && old.id == key.id)
                .cloned()
                .collect();
            let old = keys
                .into_iter()
                .filter_map(|old| {
                    map.remove(&old).map(|value| {
                        value.gate.cancel();
                        (old, value)
                    })
                })
                .collect::<Vec<_>>();
            map.insert(key.clone(), entry.take().unwrap());
            Some(old)
        }
    };
    let Some(old) = old else {
        revoke(entry.take().unwrap(), true, &key.app);
        return Err(Status::Failed);
    };
    for (old_key, old_entry) in old {
        // The native Show already replaces an existing toast in the same group.
        revoke(old_entry, old_key.group != key.group, &old_key.app);
    }
    Ok((key, serial, gate))
}
fn remove(request: &Request) -> Status {
    if (request.id.len() > 16 || request.group.len() > 16) && !long_tags_supported() {
        return Status::Unsupported;
    }
    let Ok(history) = ToastNotificationManager::History() else {
        return Status::Unavailable;
    };
    let app = HSTRING::from(&request.app_id);
    let tag = HSTRING::from(&request.id);
    if request.group.is_empty() {
        let groups = match history_groups(&history, &app, &tag) {
            Ok(groups) => groups,
            Err(status) => return status,
        };
        let removed = take_entries(Some(&request.app_id), Some(&request.id), None);
        let ok = groups
            .into_iter()
            .all(|group| history.RemoveGroupedTagWithId(&tag, &group, &app).is_ok());
        revoke_entries(removed, true, true);
        if !ok {
            return Status::Failed;
        }
    } else {
        let removed = take_entries(
            Some(&request.app_id),
            Some(&request.id),
            Some(&request.group),
        );
        let ok = history
            .RemoveGroupedTagWithId(&tag, &HSTRING::from(&request.group), &app)
            .is_ok();
        revoke_entries(removed, true, true);
        if !ok {
            return Status::Failed;
        }
    }
    Status::Accepted
}
fn clear(request: &Request) -> Status {
    let Ok(history) = ToastNotificationManager::History() else {
        return Status::Unavailable;
    };
    let removed = take_entries(Some(&request.app_id), None, None);
    let ok = history.ClearWithId(&HSTRING::from(&request.app_id)).is_ok();
    revoke_entries(removed, true, true);
    if ok {
        Status::Accepted
    } else {
        Status::Failed
    }
}
pub(super) fn dispatch(request: Request, sink: Sink) {
    if request.op == Operation::Shutdown {
        shutdown_entries();
        uninitialize();
        sink.complete(Status::Accepted);
        return;
    }
    if !initialize() {
        sink.complete(Status::Unavailable);
        return;
    }
    match request.op {
        Operation::Status | Operation::Authorize => sink.complete(status(&request.app_id)),
        Operation::Register => {
            let unsupported = request
                .actions
                .iter()
                .any(|action| action.destructive || (action.reply && !reply_supported()));
            sink.complete(if unsupported {
                Status::Unsupported
            } else {
                Status::Accepted
            });
        }
        Operation::Unregister => sink.complete(Status::Accepted),
        Operation::Show => match show(&request, sink) {
            Ok((key, serial, gate)) => {
                sink.complete(Status::Accepted);
                if let Some(signal) = gate.ready() {
                    deliver(&key, serial, sink, signal);
                }
            }
            Err(status) => sink.complete(status),
        },
        Operation::Remove => sink.complete(remove(&request)),
        Operation::Clear => sink.complete(clear(&request)),
        Operation::Shutdown => unreachable!(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn request() -> Request {
        Request {
            op: Operation::Show,
            app_id: "org.example".into(),
            app_name: "Example".into(),
            id: "notice".into(),
            title: "A < B & \"C\"".into(),
            body: "hello".into(),
            subtitle: String::new(),
            category: String::new(),
            group: String::new(),
            sound: String::new(),
            silent: false,
            priority: 1,
            delay_ms: 0,
            actions: vec![],
            attachments: vec![],
        }
    }
    #[test]
    fn xml_escapes_text_and_action_attributes() {
        let mut r = request();
        r.actions.push(Action {
            id: "reply".into(),
            title: "Send & close".into(),
            destructive: false,
            reply: true,
            placeholder: "Type \"here\"".into(),
        });
        let text = xml(&r).unwrap();
        assert!(text.contains("A &lt; B &amp; &quot;C&quot;"));
        assert!(text.contains("content=\"Send &amp; close\""));
        assert!(text.contains("placeHolderContent=\"Type &quot;here&quot;\""));
        assert!(text.contains("hint-inputId=\"sharpite-reply\""));
        r.title = "bad\u{1}".into();
        assert_eq!(xml(&r), Err(Status::Failed));
    }
    #[test]
    fn file_urls_encode_unicode_and_reject_network_paths() {
        assert_eq!(
            image_uri(r"C:\images\a &雪.png").as_deref(),
            Some("file:///C:/images/a%20%26%E9%9B%AA.png")
        );
        assert!(image_uri(r"\\server\share\image.png").is_none());
        assert!(image_uri(r"C:relative.png").is_none());
    }
    #[test]
    fn unsupported_features_are_explicit() {
        let mut r = request();
        r.priority = 2;
        assert_eq!(xml(&r), Err(Status::Unsupported));
        r.priority = 1;
        r.delay_ms = 1;
        assert_eq!(xml(&r), Err(Status::Unsupported));
        r.delay_ms = 0;
        r.sound = "custom.wav".into();
        assert_eq!(xml(&r), Err(Status::Unsupported));
        r.sound.clear();
        r.actions.push(Action {
            id: "delete".into(),
            title: "Delete".into(),
            destructive: true,
            reply: false,
            placeholder: String::new(),
        });
        assert_eq!(xml(&r), Err(Status::Unsupported));
    }
    #[test]
    fn supported_sound_aliases_are_fixed_native_events() {
        assert_eq!(
            sound_uri("mail"),
            Some("ms-winsoundevent:Notification.Mail")
        );
        assert_eq!(
            sound_uri("Notification.IM"),
            Some("ms-winsoundevent:Notification.IM")
        );
        assert_eq!(
            sound_uri("ms-winsoundevent:Notification.SMS"),
            Some("ms-winsoundevent:Notification.SMS")
        );
        assert!(sound_uri("ms-winsoundevent:Notification.Mail\"/>").is_none());
    }
    #[test]
    fn callback_gate_queues_before_completion_and_cancels() {
        let gate = Gate::new();
        assert!(gate
            .event(Signal::Action {
                action: "default".into(),
                reply: "".into()
            })
            .is_none());
        assert!(gate
            .event(Signal::Action {
                action: "dismiss".into(),
                reply: "".into()
            })
            .is_none());
        assert!(matches!(gate.ready(), Some(Signal::Action { action, .. }) if action == "default"));
        assert!(gate
            .event(Signal::Action {
                action: "dismiss".into(),
                reply: "".into()
            })
            .is_none());
        let gate = Gate::new();
        gate.cancel();
        assert!(gate.ready().is_none());
    }
    #[test]
    fn failed_render_retires_once_after_completion_and_supersedes_queued_action() {
        let gate = Gate::new();
        assert!(gate
            .event(Signal::Action {
                action: "default".into(),
                reply: String::new()
            })
            .is_none());
        assert!(gate.fail().is_none());
        assert!(matches!(gate.ready(), Some(Signal::Retire)));
        assert!(gate.fail().is_none());

        let gate = Gate::new();
        assert!(gate.ready().is_none());
        assert!(matches!(gate.fail(), Some(Signal::Retire)));
        assert!(gate.fail().is_none());

        let gate = Gate::new();
        assert!(gate.fail().is_none());
        gate.cancel();
        assert!(gate.ready().is_none());
    }
}
