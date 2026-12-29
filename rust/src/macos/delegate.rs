//! The delegate verifies the sender against WebKit's current main frame.
//! Window and URL scheme callbacks resolve the live owner before use.
use super::*;
use block2::DynBlock;
use objc2::{
    class, msg_send,
    runtime::{AnyClass, AnyProtocol, Bool, ClassBuilder, Sel},
    sel,
};
use objc2_foundation::NSString;
use std::ffi::{c_void, CStr};
use std::ptr::null;
use std::sync::OnceLock;

type Obj = *mut AnyObject;

#[path = "file_drag.rs"]
mod file_drag;

#[cfg(feature = "native-probes")]
pub(super) use file_drag::{file_drag_probe, file_drag_probe_event};

pub(super) unsafe fn disable_file_drag(w: &WindowEntry) {
    file_drag::disable(w);
}

pub(super) unsafe fn text(obj: Obj) -> *const c_char {
    if obj.is_null() {
        null()
    } else {
        msg_send![obj, UTF8String]
    }
}
pub(super) unsafe fn url(obj: Obj) -> Obj {
    if obj.is_null() {
        return null_mut();
    }
    let url: Obj = msg_send![obj, URL];
    if url.is_null() {
        return null_mut();
    }
    msg_send![url, absoluteString]
}

unsafe extern "C-unwind" fn changed(this: Obj, selector: Sel, _: Obj) {
    let Some(w) = owner(this) else { return };
    if selector == sel!(windowDidResignKey:) || selector == sel!(windowWillMiniaturize:) {
        cursor_grab::release_window(w.id);
    }
    if selector == sel!(windowWillMiniaturize:) {
        return;
    }
    if is_quitting() {
        return;
    }
    if selector == sel!(windowDidBecomeKey:) {
        w.dismissal.cancel_focus_loss();
        services::window_became_key(w.id)
    }
    if selector == sel!(windowDidResignKey:) {
        transient_hide::focus_lost(&w);
    }
    if selector == sel!(windowDidBecomeKey:) || selector == sel!(windowDidResignKey:) {
        simple_fullscreen::key_changed(&w);
        cursor_appearance::focus_changed(&w);
    }
    if selector == sel!(windowWillEnterFullScreen:) || selector == sel!(windowWillExitFullScreen:) {
        cursor_grab::release_window(w.id);
        w.fullscreen_request.set(None);
        w.fullscreen_transition.set(true);
        return;
    }
    if [
        sel!(windowDidEnterFullScreen:),
        sel!(windowDidExitFullScreen:),
        sel!(windowDidFailToEnterFullScreen:),
        sel!(windowDidFailToExitFullScreen:),
    ]
    .contains(&selector)
    {
        w.fullscreen_request.set(None);
        w.fullscreen_transition.set(false);
        window::apply_decorations(w.id);
        if selector == sel!(windowDidExitFullScreen:)
            || selector == sel!(windowDidFailToEnterFullScreen:)
        {
            fullscreen_target::restore_origin(&w);
        }
        fullscreen_target::resume_pending(&w);
    }
    if selector == sel!(windowDidMove:) || selector == sel!(windowDidResize:) {
        cursor_grab::release_outside_content(w.id);
    }
    emit(w.id, SP_WINDOW_CHANGED, null(), null());
}

unsafe extern "C-unwind" fn observe(
    this: Obj,
    _: Sel,
    key_path: Obj,
    object: Obj,
    _: Obj,
    _: *mut c_void,
) {
    let Some(w) = owner(this).filter(|w| w.view == object) else {
        return;
    };
    if is_quitting() {
        return;
    }
    let title_changed: Bool = msg_send![key_path, isEqualToString: &*NSString::from_str("title")];
    if title_changed.as_bool() {
        let title: Obj = msg_send![object, title];
        emit(w.id, SP_DOCUMENT_TITLE_CHANGED, text(title), null());
    } else {
        changed(this, sel!(windowDidResize:), null_mut());
    }
}

unsafe extern "C-unwind" fn should_close(this: Obj, _: Sel, _: Obj) -> Bool {
    Bool::new(
        is_quitting() || owner(this).is_none_or(|w| emit(w.id, SP_CLOSING, null(), null()) == 0),
    )
}

pub(super) unsafe fn observe_view(w: &WindowEntry, add: bool) {
    for field in ["canGoBack", "canGoForward", "pageZoom", "title"] {
        let key = NSString::from_str(field);
        if add {
            let _: () = msg_send![w.view,addObserver:w.delegate,forKeyPath:&*key,options:0usize,context:null_mut::<c_void>()];
        } else {
            let _: () = msg_send![w.view,removeObserver:w.delegate,forKeyPath:&*key];
        }
    }
}

unsafe extern "C-unwind" fn will_close(this: Obj, _: Sel, _: Obj) {
    let Some(w) = owner(this) else { return };
    cursor_grab::release_window(w.id);
    WINDOWS.with_borrow_mut(|v| v.remove(&w.id));
    file_drag::closed(w.id);
    simple_fullscreen::closed(&w);
    input_enabled::detach(&w);
    if let Some(downloads) = &w.browser_downloads {
        downloads.close();
    }
    services::abort_dialog(w.id);
    services::window_closed(w.id);
    notch::closed(w.id);
    observe_view(&w, false);
    let config: Obj = msg_send![w.view, configuration];
    let controller: Obj = msg_send![config, userContentController];
    let _: () =
        msg_send![controller,removeScriptMessageHandlerForName:&*NSString::from_str("sharpite")];
    assets::close_window(w.id);
    let ui: Obj = msg_send![w.view, UIDelegate];
    if ui == w.delegate {
        let _: () = msg_send![w.view, setUIDelegate: null_mut::<AnyObject>()];
    }
    let _: () = msg_send![w.view,setNavigationDelegate:null_mut::<AnyObject>()];
    let _: () = msg_send![w.window,setDelegate:null_mut::<AnyObject>()];
    let _: () = msg_send![w.window,setContentView:null_mut::<AnyObject>()];
    emit(w.id, SP_CLOSED, null(), null());
}

#[derive(Debug, PartialEq, Eq)]
struct Origin {
    scheme: String,
    host: String,
    port: u16,
}
fn origin(scheme: &str, host: &str, port: isize) -> Option<Origin> {
    if scheme.is_empty() || host.is_empty() || !(0..=65535).contains(&port) {
        return None;
    }
    let scheme = scheme.to_ascii_lowercase();
    let port = if port == 0 {
        match scheme.as_str() {
            "http" => 80,
            "https" => 443,
            _ => 0,
        }
    } else {
        port as u16
    };
    Some(Origin {
        scheme,
        host: host.to_ascii_lowercase(),
        port,
    })
}
unsafe fn owned_text(obj: Obj) -> Option<String> {
    let value = text(obj);
    if value.is_null() {
        return None;
    }
    Some(CStr::from_ptr(value).to_str().ok()?.to_owned())
}
unsafe fn security_origin(value: Obj) -> Option<Origin> {
    if value.is_null() {
        return None;
    }
    let scheme: Obj = msg_send![value, protocol];
    let host: Obj = msg_send![value, host];
    let port: isize = msg_send![value, port];
    origin(&owned_text(scheme)?, &owned_text(host)?, port)
}
unsafe fn url_origin(value: Obj) -> Option<Origin> {
    if value.is_null() {
        return None;
    }
    let scheme: Obj = msg_send![value, scheme];
    let host: Obj = msg_send![value, host];
    let user: Obj = msg_send![value, user];
    let password: Obj = msg_send![value, password];
    if !user.is_null() || !password.is_null() {
        return None;
    }
    let port_obj: Obj = msg_send![value, port];
    let port: isize = if port_obj.is_null() {
        0
    } else {
        msg_send![port_obj, integerValue]
    };
    if !port_obj.is_null() && port == 0 {
        return None;
    }
    origin(&owned_text(scheme)?, &owned_text(host)?, port)
}
fn media_kind(kind: isize) -> Option<&'static CStr> {
    match kind {
        0 => Some(c"camera"),
        1 => Some(c"microphone"),
        2 => Some(c"camera+microphone"),
        _ => None,
    }
}
fn permission_decision(value: i32) -> isize {
    match value {
        0 => 0,
        1 => 1,
        _ => 2,
    }
}
unsafe extern "C-unwind" fn media_permission(
    this: Obj,
    _: Sel,
    view: Obj,
    origin_obj: Obj,
    frame: Obj,
    kind: isize,
    handler: &DynBlock<dyn Fn(isize)>,
) {
    let decision = (|| {
        let w = owner(this).filter(|w| !is_quitting() && !view.is_null() && w.view == view)?;
        let current_delegate: Obj = msg_send![view, UIDelegate];
        if current_delegate != this || frame.is_null() {
            return None;
        }
        let main: Bool = msg_send![frame, isMainFrame];
        let frame_view: Obj = msg_send![frame, webView];
        if !main.as_bool() || frame_view != view {
            return None;
        }
        let frame_origin: Obj = msg_send![frame, securityOrigin];
        let request: Obj = msg_send![frame, request];
        let source_url: Obj = if request.is_null() {
            null_mut()
        } else {
            msg_send![request, URL]
        };
        let current_url: Obj = msg_send![view, URL];
        let expected = security_origin(origin_obj)?;
        if security_origin(frame_origin)? != expected
            || url_origin(source_url)? != expected
            || url_origin(current_url)? != expected
        {
            return None;
        }
        let current_text: Obj = msg_send![current_url, absoluteString];
        let before = owned_text(current_text)?;
        let source: Obj = msg_send![source_url, absoluteString];
        let source = owned_text(source)?;
        let source = std::ffi::CString::new(source).ok()?;
        let kind = media_kind(kind)?;
        let result = emit(w.id, SP_PERMISSION, kind.as_ptr(), source.as_ptr());
        // The callback can close or replace the window reentrantly.
        if is_quitting() || entry(w.id).is_none_or(|current| !Rc::ptr_eq(&current, &w)) {
            return None;
        }
        let ui: Obj = msg_send![view, UIDelegate];
        let now: Obj = msg_send![view, URL];
        let now_text: Obj = if now.is_null() {
            null_mut()
        } else {
            msg_send![now, absoluteString]
        };
        if ui != this || url_origin(now)? != expected || owned_text(now_text)? != before {
            return None;
        }
        Some(permission_decision(result))
    })()
    .unwrap_or(2);
    handler.call((decision,));
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe_media(w: &WindowEntry) {
    use std::sync::{
        atomic::{AtomicIsize, Ordering},
        Arc,
    };
    assert_eq!(
        origin("HTTPS", "Example.COM", 0),
        origin("https", "example.com", 443)
    );
    assert_ne!(
        origin("https", "example.com", 444),
        origin("https", "example.com", 443)
    );
    assert_ne!(
        origin("sharpite", "localhost", 0),
        origin("https", "localhost", 0)
    );
    assert!(origin("", "localhost", 0).is_none());
    assert!(origin("https", "", 0).is_none());
    assert!(origin("https", "example.com", 65536).is_none());
    assert_eq!(
        (
            permission_decision(0),
            permission_decision(1),
            permission_decision(2),
            permission_decision(99)
        ),
        (0, 1, 2, 2)
    );
    assert!(media_kind(-1).is_none() && media_kind(3).is_none());
    let answer = Arc::new(AtomicIsize::new(-1));
    let captured = answer.clone();
    let block = block2::RcBlock::new(move |value: isize| {
        captured.store(value, Ordering::SeqCst);
    });
    media_permission(
        w.delegate,
        sel!(webView:requestMediaCapturePermissionForOrigin:initiatedByFrame:type:decisionHandler:),
        w.view,
        null_mut(),
        null_mut(),
        0,
        &block,
    );
    assert_eq!(answer.load(Ordering::SeqCst), 2);
}

unsafe extern "C-unwind" fn scheme(this: Obj, selector: Sel, view: Obj, task: Obj) {
    if let Some(w) = owner(this).filter(|w| w.view == view) {
        if selector == sel!(webView:startURLSchemeTask:) {
            assets::start(w.id, task)
        } else {
            assets::stop(w.id, task)
        }
    }
}

unsafe extern "C-unwind" fn decide(
    this: Obj,
    _: Sel,
    view: Obj,
    action: Obj,
    handler: &DynBlock<dyn Fn(isize)>,
) {
    let policy = owner(this).map_or(0, |w| {
        if is_quitting() || w.view != view || action.is_null() {
            return 0;
        }
        let download = (w.block_downloads || w.browser_downloads.is_some())
            && download_policy::is_download_action(action);
        if w.block_downloads && download {
            return 0;
        }
        let frame: Obj = msg_send![action, targetFrame];
        if frame.is_null() {
            return 0;
        }
        let main: Bool = msg_send![frame, isMainFrame];
        if main.as_bool() {
            let request: Obj = msg_send![action, request];
            let target = text(url(request));
            if target.is_null() || emit(w.id, SP_NAVIGATING, target, null()) != 0 {
                return 0;
            }
        }
        if download && entry(w.id).is_some_and(|current| Rc::ptr_eq(&current, &w)) {
            2
        } else if download {
            0
        } else {
            1
        }
    });
    handler.call((policy,));
}

unsafe extern "C-unwind" fn nav(this: Obj, selector: Sel, view: Obj, _: Obj) {
    if let Some(w) = owner(this).filter(|w| w.view == view && !is_quitting()) {
        let kind = if selector == sel!(webView:didCommitNavigation:) {
            SP_COMMITTED
        } else {
            SP_READY
        };
        emit(w.id, kind, text(url(view)), null());
    }
}

unsafe extern "C-unwind" fn failed(this: Obj, selector: Sel, view: Obj, _: Obj, error: Obj) {
    let Some(w) = owner(this).filter(|w| w.view == view && !is_quitting()) else {
        return;
    };
    let domain: Obj = msg_send![error, domain];
    let code: isize = msg_send![error, code];
    let is_url: Bool = msg_send![domain,isEqualToString:&*NSString::from_str("NSURLErrorDomain")];
    let is_webkit: Bool =
        msg_send![domain,isEqualToString:&*NSString::from_str("WebKitErrorDomain")];
    if (is_url.as_bool() && code == -999) || (is_webkit.as_bool() && code == 102) {
        return;
    }
    let kind = if selector == sel!(webView:didFailNavigation:withError:) {
        SP_LOAD_FAILED
    } else {
        SP_PROVISIONAL_FAILED
    };
    let description: Obj = msg_send![error, localizedDescription];
    emit(w.id, kind, text(description), null());
}

unsafe extern "C-unwind" fn terminated(this: Obj, _: Sel, view: Obj) {
    if let Some(w) = owner(this).filter(|w| w.view == view && !is_quitting()) {
        emit(
            w.id,
            SP_PROCESS_LOST,
            c"WebKit web process terminated".as_ptr(),
            null(),
        );
    }
}

unsafe extern "C-unwind" fn message(this: Obj, _: Sel, _: Obj, message: Obj) {
    let Some(w) = owner(this).filter(|_| !is_quitting()) else {
        return;
    };
    let frame: Obj = msg_send![message, frameInfo];
    let main: Bool = msg_send![frame, isMainFrame];
    let body: Obj = msg_send![message, body];
    let is_string: Bool = msg_send![body,isKindOfClass:class!(NSString)];
    if !main.as_bool() || !is_string.as_bool() {
        return;
    }
    let request: Obj = msg_send![frame, request];
    let sender = url(request);
    let current = url(w.view);
    if sender.is_null() || current.is_null() {
        return;
    }
    let same: Bool = msg_send![sender,isEqualToString:current];
    if same.as_bool() {
        emit(w.id, SP_MESSAGE, text(body), text(sender));
    }
}

pub(super) unsafe fn delegate_class() -> &'static AnyClass {
    static CLASS: OnceLock<&AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut b = ClassBuilder::new(c"SharpiteWindowDelegate", class!(NSObject)).unwrap();
        for name in [
            c"NSWindowDelegate",
            c"WKNavigationDelegate",
            c"WKURLSchemeHandler",
            c"WKScriptMessageHandler",
            c"WKUIDelegate",
        ] {
            if let Some(protocol) = AnyProtocol::get(name) {
                b.add_protocol(protocol);
            }
        }
        for selector in [
            sel!(windowDidMove:),
            sel!(windowDidResize:),
            sel!(windowDidBecomeKey:),
            sel!(windowDidResignKey:),
            sel!(windowWillMiniaturize:),
            sel!(windowDidMiniaturize:),
            sel!(windowDidDeminiaturize:),
            sel!(windowWillEnterFullScreen:),
            sel!(windowWillExitFullScreen:),
            sel!(windowDidEnterFullScreen:),
            sel!(windowDidExitFullScreen:),
            sel!(windowDidFailToEnterFullScreen:),
            sel!(windowDidFailToExitFullScreen:),
        ] {
            b.add_method(selector, changed as unsafe extern "C-unwind" fn(_, _, _));
        }
        b.add_method(
            sel!(observeValueForKeyPath:ofObject:change:context:),
            observe as unsafe extern "C-unwind" fn(_, _, _, _, _, _),
        );
        b.add_method(
            sel!(windowShouldClose:),
            should_close as unsafe extern "C-unwind" fn(_, _, _) -> _,
        );
        b.add_method(
            sel!(windowWillClose:),
            will_close as unsafe extern "C-unwind" fn(_, _, _),
        );
        for selector in [
            sel!(webView:startURLSchemeTask:),
            sel!(webView:stopURLSchemeTask:),
        ] {
            b.add_method(selector, scheme as unsafe extern "C-unwind" fn(_, _, _, _));
        }
        b.add_method(
            sel!(webView:decidePolicyForNavigationAction:decisionHandler:),
            decide as unsafe extern "C-unwind" fn(_, _, _, _, _),
        );
        for selector in [
            sel!(webView:didCommitNavigation:),
            sel!(webView:didFinishNavigation:),
        ] {
            b.add_method(selector, nav as unsafe extern "C-unwind" fn(_, _, _, _));
        }
        for selector in [
            sel!(webView:didFailNavigation:withError:),
            sel!(webView:didFailProvisionalNavigation:withError:),
        ] {
            b.add_method(
                selector,
                failed as unsafe extern "C-unwind" fn(_, _, _, _, _),
            );
        }
        b.add_method(
            sel!(webViewWebContentProcessDidTerminate:),
            terminated as unsafe extern "C-unwind" fn(_, _, _),
        );
        b.add_method(
            sel!(userContentController:didReceiveScriptMessage:),
            message as unsafe extern "C-unwind" fn(_, _, _, _),
        );
        b.add_method(
            sel!(webView:requestMediaCapturePermissionForOrigin:initiatedByFrame:type:decisionHandler:),
            media_permission as unsafe extern "C-unwind" fn(_, _, _, _, _, _, _),
        );
        b.register()
    })
}

unsafe extern "C-unwind" fn focusable(this: Obj, _: Sel) -> Bool {
    Bool::new(owner(this).is_none_or(|w| w.focusable.get()))
}

pub(super) unsafe fn window_class() -> &'static AnyClass {
    static CLASS: OnceLock<&AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut b = ClassBuilder::new(c"SharpiteNativeWindow", class!(NSWindow)).unwrap();
        b.add_method(
            sel!(cancelOperation:),
            fullscreen_escape::cancel_operation as unsafe extern "C-unwind" fn(_, _, _),
        );
        for selector in [sel!(canBecomeKeyWindow), sel!(canBecomeMainWindow)] {
            b.add_method(
                selector,
                focusable as unsafe extern "C-unwind" fn(_, _) -> _,
            );
        }
        b.register()
    })
}

unsafe fn file_urls(sender: Obj) -> Obj {
    let board: Obj = msg_send![sender, draggingPasteboard];
    let classes: Obj = msg_send![class!(NSArray),arrayWithObject:class!(NSURL)];
    let yes: Obj = msg_send![class!(NSNumber),numberWithBool:Bool::YES];
    let options: Obj = msg_send![class!(NSDictionary),dictionaryWithObject:yes,forKey:objc2_app_kit::NSPasteboardURLReadingFileURLsOnlyKey];
    msg_send![board,readObjectsForClasses:classes,options:options]
}

unsafe extern "C-unwind" fn dragging(this: Obj, _: Sel, sender: Obj) -> usize {
    if let Some(w) = owner(this).filter(|w| w.accepts_files.get()) {
        if file_drag::enabled(&w) {
            if let Some(operation) = file_drag::entered(&w, sender) {
                return operation;
            }
        } else {
            let urls = file_urls(sender);
            let count: usize = msg_send![urls, count];
            if count > 0 {
                return 1;
            }
        }
    }
    msg_send![super(this,class!(WKWebView)),draggingEntered:sender]
}

unsafe extern "C-unwind" fn dragging_updated(this: Obj, _: Sel, sender: Obj) -> usize {
    owner(this).and_then(|w| file_drag::updated(&w, sender))
        .unwrap_or_else(|| msg_send![super(this,class!(WKWebView)),draggingUpdated:sender])
}

unsafe extern "C-unwind" fn dragging_prepare(this: Obj, _: Sel, sender: Obj) -> Bool {
    owner(this).and_then(|w| file_drag::prepare(&w, sender))
        .unwrap_or_else(|| msg_send![super(this,class!(WKWebView)),prepareForDragOperation:sender])
}

unsafe extern "C-unwind" fn dragging_left(this: Obj, selector: Sel, sender: Obj) {
    let ended = selector == sel!(draggingEnded:);
    if owner(this).is_some_and(|w| file_drag::left(&w, sender, ended)) {
        return;
    }
    if ended {
        let responds: Bool = msg_send![class!(WKWebView), instancesRespondToSelector: selector];
        if responds.as_bool() {
            let _: () = msg_send![super(this,class!(WKWebView)),draggingEnded:sender];
        }
    } else {
        let _: () = msg_send![super(this,class!(WKWebView)),draggingExited:sender];
    }
}

unsafe extern "C-unwind" fn perform(this: Obj, _: Sel, sender: Obj) -> Bool {
    let w = owner(this);
    if let Some(result) = w.as_ref().and_then(|w| file_drag::dropped(w, sender)) {
        return result;
    }
    if let Some(w) = w.filter(|w| w.accepts_files.get() && !file_drag::enabled(w)) {
        let urls = file_urls(sender);
        let count: usize = msg_send![urls, count];
        for i in 0..count {
            let item: Obj = msg_send![urls,objectAtIndex:i];
            let file: Bool = msg_send![item, isFileURL];
            let path: Obj = msg_send![item, path];
            let absolute: Bool = msg_send![path, isAbsolutePath];
            if file.as_bool() && absolute.as_bool() {
                emit(w.id, SP_FILE_DROP, text(path), null());
            }
        }
        if count > 0 {
            return Bool::YES;
        }
    }
    msg_send![super(this,class!(WKWebView)),performDragOperation:sender]
}

unsafe extern "C-unwind" fn accepts_first_mouse(this: Obj, _: Sel, event: Obj) -> Bool {
    if owner(this).is_some_and(|w| w.accept_first_mouse) {
        return Bool::YES;
    }
    msg_send![super(this,class!(WKWebView)),acceptsFirstMouse:event]
}

pub(super) unsafe fn view_class() -> &'static AnyClass {
    static CLASS: OnceLock<&AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut b = ClassBuilder::new(c"SharpiteWebView", class!(WKWebView)).unwrap();
        b.add_method(
            sel!(resetCursorRects),
            cursor_appearance::reset_cursor_rects as unsafe extern "C-unwind" fn(_, _),
        );
        b.add_method(
            sel!(cursorUpdate:),
            cursor_appearance::cursor_update as unsafe extern "C-unwind" fn(_, _, _),
        );
        b.add_method(
            sel!(acceptsFirstMouse:),
            accepts_first_mouse as unsafe extern "C-unwind" fn(_, _, _) -> _,
        );
        b.add_method(
            sel!(draggingEntered:),
            dragging as unsafe extern "C-unwind" fn(_, _, _) -> _,
        );
        b.add_method(
            sel!(draggingUpdated:),
            dragging_updated as unsafe extern "C-unwind" fn(_, _, _) -> _,
        );
        b.add_method(
            sel!(prepareForDragOperation:),
            dragging_prepare as unsafe extern "C-unwind" fn(_, _, _) -> _,
        );
        for selector in [sel!(draggingExited:), sel!(draggingEnded:)] {
            b.add_method(selector, dragging_left as unsafe extern "C-unwind" fn(_, _, _));
        }
        b.add_method(
            sel!(performDragOperation:),
            perform as unsafe extern "C-unwind" fn(_, _, _) -> _,
        );
        b.register()
    })
}
