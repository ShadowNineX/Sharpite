//! Open one authorized URL in the exact application selected by the host.
use block2::RcBlock;
use objc2::{rc::autoreleasepool, rc::Retained};
use objc2_app_kit::{NSRunningApplication, NSWorkspace, NSWorkspaceOpenConfiguration};
use objc2_foundation::{NSArray, NSBundle, NSError, NSString, NSURL};
use std::{
    ffi::{c_char, c_void, CStr},
    fs,
    path::{Path, PathBuf},
    ptr,
    sync::{
        atomic::{AtomicI32, Ordering},
        Arc,
    },
};

const PENDING: i32 = 0;
const OPENED: i32 = 1;
const FAILED: i32 = 2;

struct Request(Arc<AtomicI32>);

fn canonical_path(path: &Path) -> Option<PathBuf> {
    if !path.is_absolute() {
        return None;
    }
    fs::canonicalize(path).ok()
}

fn application_url(path: &str) -> Option<(Retained<NSURL>, PathBuf)> {
    let path_on_disk = Path::new(path);
    if !path_on_disk
        .extension()
        .is_some_and(|extension| extension.eq_ignore_ascii_case("app"))
    {
        return None;
    }
    let bundle_path = canonical_path(path_on_disk)?;
    if bundle_path != path_on_disk || !bundle_path.is_dir() {
        return None;
    }
    let url = NSURL::fileURLWithPath_isDirectory(&NSString::from_str(path), true);
    let bundle = NSBundle::bundleWithURL(&url)?;
    let executable = bundle.executableURL()?.path()?.to_string();
    let executable = canonical_path(Path::new(&executable))?;
    if !executable.starts_with(&bundle_path) || !executable.is_file() {
        return None;
    }
    Some((url, bundle_path))
}

fn target_url(target: &str, kind: i32) -> Option<Retained<NSURL>> {
    if target.chars().any(char::is_control) {
        return None;
    }
    let value = NSString::from_str(target);
    match kind {
        0 => {
            let path = Path::new(target);
            if canonical_path(path)? != path {
                return None;
            }
            Some(NSURL::fileURLWithPath(&value))
        }
        1 => NSURL::URLWithString(&value).filter(|url| !url.isFileURL() && url.scheme().is_some()),
        _ => None,
    }
}

fn completed_for_bundle(actual: Option<&NSURL>, expected: &Path, has_error: bool) -> bool {
    if has_error {
        return false;
    }
    actual
        .filter(|url| url.isFileURL())
        .and_then(NSURL::path)
        .and_then(|path| canonical_path(Path::new(&path.to_string())))
        .is_some_and(|path| path == expected)
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_named_open_start(
    bundle: *const c_char,
    target: *const c_char,
    target_kind: i32,
) -> *mut c_void {
    if bundle.is_null() || target.is_null() {
        return ptr::null_mut();
    }
    let (Ok(bundle), Ok(target)) = (
        CStr::from_ptr(bundle).to_str(),
        CStr::from_ptr(target).to_str(),
    ) else {
        return ptr::null_mut();
    };
    autoreleasepool(|_| {
        let Some((application_url, expected_bundle)) = application_url(bundle) else {
            return ptr::null_mut();
        };
        let Some(target) = target_url(target, target_kind) else {
            return ptr::null_mut();
        };
        let urls = NSArray::<NSURL>::arrayWithObject(&target);
        let configuration = NSWorkspaceOpenConfiguration::configuration();
        configuration.setAllowsRunningApplicationSubstitution(false);
        configuration.setPromptsUserIfNeeded(false);

        let result = Arc::new(AtomicI32::new(PENDING));
        let completion_result = Arc::clone(&result);
        // AppKit runs completion on a concurrent queue. The request owner can
        // abandon observation without leaving a callback into managed code.
        let completion =
            RcBlock::new(move |app: *mut NSRunningApplication, error: *mut NSError| {
                let opened = autoreleasepool(|_| {
                    let actual = app.as_ref().and_then(NSRunningApplication::bundleURL);
                    completed_for_bundle(actual.as_deref(), &expected_bundle, !error.is_null())
                });
                completion_result.store(if opened { OPENED } else { FAILED }, Ordering::Release);
            });
        NSWorkspace::sharedWorkspace()
            .openURLs_withApplicationAtURL_configuration_completionHandler(
                &urls,
                &application_url,
                &configuration,
                Some(&*completion),
            );
        Box::into_raw(Box::new(Request(result))).cast()
    })
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_named_open_result(handle: *const c_void) -> i32 {
    handle
        .cast::<Request>()
        .as_ref()
        .map_or(FAILED, |request| request.0.load(Ordering::Acquire))
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_named_open_release(handle: *mut c_void) {
    if !handle.is_null() {
        drop(Box::from_raw(handle.cast::<Request>()));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn file_and_uri_targets_use_distinct_appkit_url_kinds() {
        autoreleasepool(|_| {
            let file = target_url("/", 0).unwrap();
            assert!(file.isFileURL());
            assert_eq!(file.path().unwrap().to_string(), "/");
            let uri = target_url("sharpite-test:one%20target", 1).unwrap();
            assert!(!uri.isFileURL());
            assert_eq!(uri.scheme().unwrap().to_string(), "sharpite-test");
            assert!(target_url("relative", 0).is_none());
            assert!(target_url("relative", 1).is_none());
            assert!(target_url("file:///", 1).is_none());
            assert!(target_url("/", 2).is_none());
        });
    }

    #[test]
    fn successful_completion_requires_the_exact_returned_bundle() {
        autoreleasepool(|_| {
            let actual = NSURL::fileURLWithPath(&NSString::from_str("/"));
            let expected = Path::new("/");
            assert!(completed_for_bundle(Some(&actual), expected, false));
            assert!(!completed_for_bundle(Some(&actual), expected, true));
            assert!(!completed_for_bundle(None, expected, false));
            assert!(!completed_for_bundle(
                Some(&actual),
                Path::new("/System"),
                false
            ));
            let remote =
                NSURL::URLWithString(&NSString::from_str("https://example.test/")).unwrap();
            assert!(!completed_for_bundle(Some(&remote), expected, false));
        });
    }
}
