use super::*;
use windows::Win32::System::Com::CoTaskMemFree;

const PREFIX: &str = "sharpite:file-drop:";
const MAX_HEADER_BYTES: usize = 4096;
const MAX_PATHS: u32 = 64;
const MAX_PATH_LENGTH: usize = 32 * 1024;
const MAX_PATH_BYTES: usize = 128 * 1024;

// The first call admits the header and source with null paths and a zero count.
// The second supplies borrowed strings from COM, valid for that call only.
pub type Callback = unsafe extern "C" fn(
    id: i32,
    header: *const c_char,
    source: *const c_char,
    paths: *const *const c_char,
    count: i32,
) -> i32;

pub(super) fn is_message(message: &str) -> bool {
    message.starts_with(PREFIX)
}

pub(super) unsafe fn receive(
    w: &Window,
    web: &ICoreWebView2,
    args: &ICoreWebView2WebMessageReceivedEventArgs,
    message: &str,
    source: &str,
) {
    let Some(header) = message
        .strip_prefix(PREFIX)
        .filter(|value| !value.is_empty() && value.len() <= MAX_HEADER_BYTES)
        .and_then(|value| CString::new(value).ok())
    else {
        return;
    };
    let Some(callback) = w.browser_file_drop.borrow().clone() else {
        return;
    };
    let committed = w.committed.get();
    let latest = w.latest.get();
    let Ok(source_arg) = CString::new(source) else {
        return;
    };

    // Both COM and the managed callback may pump messages on this STA.
    let current = || {
        committed != 0
            && !w.error_page.get()
            && w.committed.get() == committed
            && w.latest.get() == latest
            && !w.drops.get()
            && w.active()
            && w.web().as_ref() == Some(web)
            && w.browser_file_drop
                .borrow()
                .as_ref()
                .is_some_and(|active| Rc::ptr_eq(active, &callback))
    };
    let same_source =
        || current() && string(|p| web.Source(p)).is_ok_and(|value| value == source) && current();
    if !same_source()
        || callback(
            w.id,
            header.as_ptr(),
            source_arg.as_ptr(),
            std::ptr::null(),
            0,
        ) != 1
        || !same_source()
    {
        return;
    }

    let Ok(objects) = args
        .cast::<ICoreWebView2WebMessageReceivedEventArgs2>()
        .and_then(|args| args.AdditionalObjects())
    else {
        return;
    };
    let mut count = 0;
    if !current() || objects.Count(&mut count).is_err() || count == 0 || count > MAX_PATHS {
        return;
    }

    let mut paths = Vec::with_capacity(count as usize);
    let mut bytes = 0;
    for index in 0..count {
        if !current() {
            return;
        }
        let Ok(file) = objects
            .GetValueAtIndex(index)
            .and_then(|object| object.cast::<ICoreWebView2File>())
        else {
            return;
        };
        if !current() {
            return;
        }
        let Some(path) = read_path(&file) else { return };
        bytes += path.as_bytes_with_nul().len();
        if bytes > MAX_PATH_BYTES {
            return;
        }
        paths.push(path);
    }

    if same_source() {
        let pointers: Vec<_> = paths.iter().map(|path| path.as_ptr()).collect();
        callback(
            w.id,
            header.as_ptr(),
            source_arg.as_ptr(),
            pointers.as_ptr(),
            count as i32,
        );
    }
}

unsafe fn read_path(file: &ICoreWebView2File) -> Option<CString> {
    let mut path = PWSTR::null();
    let read = file.Path(&mut path);
    if path.is_null() {
        return None;
    }
    let result = if read.is_ok() {
        (0..MAX_PATH_LENGTH)
            .find(|&len| *path.0.add(len) == 0)
            .and_then(|len| decode_path(std::slice::from_raw_parts(path.0, len)))
    } else {
        None
    };
    CoTaskMemFree(Some(path.0.cast()));
    result
}

fn decode_path(units: &[u16]) -> Option<CString> {
    let path = String::from_utf16(units).ok()?;
    if path.len() > MAX_PATH_LENGTH || !std::path::Path::new(&path).is_absolute() {
        return None;
    }
    CString::new(path).ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn browser_drop_mode_and_native_ole_are_mutually_exclusive() {
        unsafe extern "C" fn callback(
            _: i32,
            _: *const c_char,
            _: *const c_char,
            _: *const *const c_char,
            _: i32,
        ) -> i32 {
            0
        }

        let w = Rc::new(Window {
            id: 1,
            ..Default::default()
        });
        WINDOWS.with_borrow_mut(|windows| windows.insert(w.id, w.clone()));
        assert_eq!(sp_webview_browser_file_drop(w.id, Some(callback)), 1);
        assert_eq!(unsafe { sp_extra(w.id, SP_DROPS, 1, std::ptr::null()) }, 0);
        assert!(!w.drops.get());
        assert_eq!(sp_webview_browser_file_drop(w.id, None), 1);
        assert_eq!(unsafe { sp_extra(w.id, SP_DROPS, 1, std::ptr::null()) }, 1);
        assert_eq!(sp_webview_browser_file_drop(w.id, Some(callback)), 0);
        assert!(w.drops.get());
        unsafe { sp_webview_detach(w.id) };
    }

    #[test]
    fn browser_drop_paths_require_absolute_valid_unicode_within_the_limit() {
        let encode = |path: &str| path.encode_utf16().collect::<Vec<_>>();
        let path = r"C:\Sharpite fixture\日本語.txt";
        assert_eq!(decode_path(&encode(path)).unwrap().to_str().unwrap(), path);
        assert!(decode_path(&encode("relative.txt")).is_none());
        assert!(decode_path(&encode("C:relative.txt")).is_none());
        assert!(decode_path(&encode("\\root-relative.txt")).is_none());
        assert!(decode_path(&encode("C:\\bad\0path.txt")).is_none());
        assert!(decode_path(&[0x0043, 0x003a, 0x005c, 0xd800]).is_none());
        assert!(decode_path(&encode(&format!(
            "C:\\{}",
            "日".repeat(MAX_PATH_LENGTH / 3)
        )))
        .is_none());
    }
}
