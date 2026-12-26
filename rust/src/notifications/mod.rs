//! Optional rich desktop notifications. All UI calls own decoded values before
//! returning. Only the static callback and a numeric ticket survive the call.
use std::ffi::{c_char, CString};

#[cfg_attr(windows, path = "windows.rs")]
#[cfg_attr(target_os = "linux", path = "linux.rs")]
#[cfg_attr(target_os = "macos", path = "macos.rs")]
mod platform;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum Operation {
    Status,
    Authorize,
    Register,
    Unregister,
    Show,
    Remove,
    Clear,
    Shutdown,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
#[repr(i32)]
#[allow(dead_code)]
enum Status {
    Unavailable,
    Allowed,
    Denied,
    Undetermined,
    Accepted,
    Unsupported,
    Failed,
}

#[derive(Clone, Debug)]
#[allow(dead_code)]
struct Action {
    id: String,
    title: String,
    destructive: bool,
    reply: bool,
    placeholder: String,
}

#[derive(Clone, Debug)]
#[allow(dead_code)]
struct Request {
    op: Operation,
    app_id: String,
    app_name: String,
    id: String,
    title: String,
    body: String,
    subtitle: String,
    category: String,
    group: String,
    sound: String,
    silent: bool,
    priority: i32,
    delay_ms: i64,
    actions: Vec<Action>,
    attachments: Vec<String>,
}

type Callback = unsafe extern "C" fn(i64, i32, *const c_char, *const c_char, *const c_char);

#[derive(Clone, Copy)]
struct Sink {
    ticket: i64,
    callback: Callback,
}

impl Sink {
    fn complete(self, status: Status) {
        let empty = std::ptr::null();
        unsafe { (self.callback)(self.ticket, status as i32, empty, empty, empty) };
    }

    // Retire the ticket without reporting a user gesture. An empty action is
    // reserved for this signal and cannot be registered as a button.
    #[cfg(not(target_os = "macos"))]
    fn retire(self, id: &str) {
        self.action(id, "", "");
    }

    fn action(self, id: &str, action: &str, reply: &str) {
        if id.len() > 64 || action.len() > 64 || reply.len() > 65536 {
            return;
        }
        let (Ok(id), Ok(action), Ok(reply)) =
            (CString::new(id), CString::new(action), CString::new(reply))
        else {
            return;
        };
        unsafe {
            (self.callback)(
                self.ticket,
                -1,
                id.as_ptr(),
                action.as_ptr(),
                reply.as_ptr(),
            )
        };
    }
}

fn key(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 64
        && value
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-' | b'.'))
}

fn flag(value: &str) -> Option<bool> {
    match value {
        "0" => Some(false),
        "1" => Some(true),
        _ => None,
    }
}

// One bounded UTF-8 block avoids pointer-size assumptions about string arrays.
// Every field, including the final one, is terminated by NUL.
fn decode(op: i32, data: &[u8]) -> Option<Request> {
    let op = match op {
        0 => Operation::Status,
        1 => Operation::Authorize,
        2 => Operation::Register,
        3 => Operation::Unregister,
        4 => Operation::Show,
        5 => Operation::Remove,
        6 => Operation::Clear,
        7 => Operation::Shutdown,
        _ => return None,
    };
    let mut fields = std::str::from_utf8(data)
        .ok()?
        .strip_suffix('\0')?
        .split('\0');
    let mut request = Request {
        op,
        app_id: fields.next()?.into(),
        app_name: fields.next()?.into(),
        id: fields.next()?.into(),
        title: fields.next()?.into(),
        body: fields.next()?.into(),
        subtitle: fields.next()?.into(),
        category: fields.next()?.into(),
        group: fields.next()?.into(),
        sound: fields.next()?.into(),
        silent: flag(fields.next()?)?,
        priority: fields.next()?.parse().ok()?,
        delay_ms: fields.next()?.parse().ok()?,
        actions: Vec::new(),
        attachments: Vec::new(),
    };
    if request.app_id.is_empty()
        || request.app_id.len() > 128
        || !(0..=3).contains(&request.priority)
        || request.delay_ms < 0
        || (matches!(op, Operation::Show | Operation::Remove) && !key(&request.id))
        || (matches!(op, Operation::Register | Operation::Unregister) && !key(&request.category))
        || (!request.category.is_empty() && !key(&request.category))
        || (!request.group.is_empty() && !key(&request.group))
    {
        return None;
    }
    let count = fields.next()?.parse::<usize>().ok()?;
    if count > 4 {
        return None;
    }
    for _ in 0..count {
        let action = Action {
            id: fields.next()?.into(),
            title: fields.next()?.into(),
            destructive: flag(fields.next()?)?,
            reply: flag(fields.next()?)?,
            placeholder: fields.next()?.into(),
        };
        if !key(&action.id)
            || matches!(action.id.as_str(), "default" | "dismiss")
            || request
                .actions
                .iter()
                .any(|a| a.id == action.id || a.reply && action.reply)
        {
            return None;
        }
        request.actions.push(action);
    }
    let count = fields.next()?.parse::<usize>().ok()?;
    if count > 8 {
        return None;
    }
    for _ in 0..count {
        let path = fields.next()?;
        if !std::path::Path::new(path).is_absolute() {
            return None;
        }
        request.attachments.push(path.to_owned());
    }
    fields.next().is_none().then_some(request)
}

#[no_mangle]
pub unsafe extern "C" fn sp_notification_request(
    op: i32,
    ticket: i64,
    data: *const u8,
    len: i32,
    callback: Option<Callback>,
) -> i32 {
    let Some(callback) = callback else {
        return 0;
    };
    if data.is_null() || !(1..=131072).contains(&len) || ticket <= 0 {
        return 0;
    }
    let Some(request) = decode(op, std::slice::from_raw_parts(data, len as usize)) else {
        return 0;
    };
    platform::dispatch(request, Sink { ticket, callback });
    1
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn notification_fields_are_bounded_and_unambiguous() {
        let mut fields = vec![
            "org.example",
            "App",
            "msg",
            "Title",
            "A\nB",
            "",
            "mail",
            "",
            "",
            "0",
            "1",
            "0",
            "1",
            "read",
            "Read",
            "0",
            "0",
            "",
            "0",
            "",
        ];
        let show = |fields: &[&str]| decode(4, fields.join("\0").as_bytes());
        let request = show(&fields).unwrap();
        assert_eq!(request.body, "A\nB");
        assert_eq!(request.actions[0].id, "read");
        assert!(show(&fields[..18]).is_none());
        fields[13] = "default";
        assert!(show(&fields).is_none());
        fields[12] = "999999";
        assert!(show(&fields).is_none());
        assert!(decode(4, &[0xff, 0]).is_none());
    }
}
