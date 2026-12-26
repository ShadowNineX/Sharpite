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
use std::ffi::c_void;
use std::ptr::null;
use std::sync::OnceLock;

type Obj = *mut AnyObject;

unsafe fn text(obj: Obj) -> *const c_char {
    if obj.is_null() {
        null()
    } else {
        msg_send![obj, UTF8String]
    }
}
unsafe fn url(obj: Obj) -> Obj {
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
    if is_quitting() {
        return;
    }
    if selector == sel!(windowDidBecomeKey:) {
        services::window_became_key(w.id)
    }
    if selector == sel!(windowWillEnterFullScreen:) || selector == sel!(windowWillExitFullScreen:) {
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
        w.fullscreen_transition.set(false);
        window::apply_decorations(w.id);
    }
    emit(w.id, SP_WINDOW_CHANGED, null(), null());
}

unsafe extern "C-unwind" fn observe(
    this: Obj,
    _: Sel,
    _: Obj,
    object: Obj,
    _: Obj,
    _: *mut c_void,
) {
    if owner(this).is_some_and(|w| w.view == object) {
        changed(this, sel!(windowDidResize:), null_mut())
    }
}

unsafe extern "C-unwind" fn should_close(this: Obj, _: Sel, _: Obj) -> Bool {
    Bool::new(
        is_quitting() || owner(this).is_none_or(|w| emit(w.id, SP_CLOSING, null(), null()) == 0),
    )
}

pub(super) unsafe fn observe_view(w: &WindowEntry, add: bool) {
    for field in ["canGoBack", "canGoForward", "pageZoom"] {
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
    WINDOWS.with_borrow_mut(|v| v.remove(&w.id));
    services::abort_dialog(w.id);
    services::window_closed(w.id);
    notch::closed(w.id);
    observe_view(&w, false);
    let config: Obj = msg_send![w.view, configuration];
    let controller: Obj = msg_send![config, userContentController];
    let _: () =
        msg_send![controller,removeScriptMessageHandlerForName:&*NSString::from_str("sharpite")];
    assets::close_window(w.id);
    let _: () = msg_send![w.view,setNavigationDelegate:null_mut::<AnyObject>()];
    let _: () = msg_send![w.window,setDelegate:null_mut::<AnyObject>()];
    let _: () = msg_send![w.window,setContentView:null_mut::<AnyObject>()];
    emit(w.id, SP_CLOSED, null(), null());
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
    let allowed = owner(this).is_some_and(|w| {
        if is_quitting() || w.view != view {
            return false;
        }
        let frame: Obj = msg_send![action, targetFrame];
        if frame.is_null() {
            return false;
        }
        let main: Bool = msg_send![frame, isMainFrame];
        if !main.as_bool() {
            return true;
        }
        let request: Obj = msg_send![action, request];
        let target = text(url(request));
        !target.is_null() && emit(w.id, SP_NAVIGATING, target, null()) == 0
    });
    handler.call((allowed as isize,));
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
    if owner(this).is_some_and(|w| w.accepts_files.get()) {
        let urls = file_urls(sender);
        let count: usize = msg_send![urls, count];
        if count > 0 {
            return 1;
        }
    }
    msg_send![super(this,class!(WKWebView)),draggingEntered:sender]
}

unsafe extern "C-unwind" fn perform(this: Obj, _: Sel, sender: Obj) -> Bool {
    if let Some(w) = owner(this).filter(|w| w.accepts_files.get()) {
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

pub(super) unsafe fn view_class() -> &'static AnyClass {
    static CLASS: OnceLock<&AnyClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        let mut b = ClassBuilder::new(c"SharpiteWebView", class!(WKWebView)).unwrap();
        b.add_method(
            sel!(draggingEntered:),
            dragging as unsafe extern "C-unwind" fn(_, _, _) -> _,
        );
        b.add_method(
            sel!(performDragOperation:),
            perform as unsafe extern "C-unwind" fn(_, _, _) -> _,
        );
        b.register()
    })
}
