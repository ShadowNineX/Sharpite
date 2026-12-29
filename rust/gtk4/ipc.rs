//! Document-scoped script messages and host sends for local GTK 4 app views.
use crate::{gtk::*, host};
use std::{
    cell::RefCell,
    ffi::{c_ulong, CStr, CString},
    ptr::{null, null_mut, NonNull},
};

struct Document {
    uri: CString,
    token: CString,
    cancel: NonNull<GCancellable>,
    stage: Stage,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Stage {
    Committed,
    Binding,
    Releasing,
    Ready,
}

impl Stage {
    fn exchanges_messages(self) -> bool {
        matches!(self, Self::Releasing | Self::Ready)
    }
}

// The WebKit user script runs before the app's first script. Hold its hello and
// early invokes until the UI process binds a token to the committed document.
const POST_SCRIPT: &[u8] = br#"(()=>{
if(globalThis!==globalThis.top||!location.href.startsWith('sharpite://localhost/'))return;
const pipe=globalThis.webkit.messageHandlers.sharpite;
const post=pipe.postMessage.bind(pipe);
let token=null, live=false, suspended=false, pending=[], queuedLength=0;
globalThis.addEventListener('pagehide',()=>{
token=null;live=false;suspended=true;pending=[];queuedLength=0;
});
globalThis.addEventListener('pageshow',()=>{suspended=false;});
Object.defineProperty(globalThis,'__sharpiteGtk4Document',{get:()=>token});
Object.defineProperty(globalThis,'__sharpiteGtk4Connect',{value:(candidate,release)=>{
if(suspended)return null;
if(!release){if(live)return null;token=candidate;return token;}
if(live||candidate!==token)return null;
live=true;
const messages=pending;pending=[];queuedLength=0;
for(const text of messages)post(token+'\n'+text);
return token;
}});
Object.defineProperty(globalThis,'__sharpitePost',{value:text=>{
if(typeof text!=='string'||globalThis!==globalThis.top||suspended)return;
if(live)post(token+'\n'+text);
else if(pending.length<64&&queuedLength+text.length<=2000000){
pending.push(text);queuedLength+=text.length;
}
}});
"#;

impl Drop for Document {
    fn drop(&mut self) {
        unsafe {
            g_cancellable_cancel(self.cancel.as_ptr());
            g_object_unref(self.cancel.as_ptr().cast());
        }
    }
}

pub(super) struct Channel {
    manager: NonNull<WebKitUserContentManager>,
    handler: c_ulong,
    document: RefCell<Option<Document>>,
}

impl Channel {
    pub(super) unsafe fn new(
        view: *mut WebKitWebView,
        id: i32,
        initializer: &CStr,
    ) -> Option<Self> {
        let manager = NonNull::new(webkit_web_view_get_user_content_manager(view))?;
        let mut source = POST_SCRIPT.to_vec();
        source.extend_from_slice(b"\n;(()=>{\n");
        source.extend_from_slice(initializer.to_bytes());
        source.extend_from_slice(b"\n})();\n})();");
        let source = CString::new(source).ok()?;
        let script = NonNull::new(webkit_user_script_new(
            source.as_ptr(),
            WEBKIT_USER_CONTENT_INJECT_TOP_FRAME,
            WEBKIT_USER_SCRIPT_INJECT_AT_DOCUMENT_START,
            null(),
            null(),
        ))?;
        let handler = g_signal_connect_data(
            manager.as_ptr().cast(),
            c"script-message-received::sharpite".as_ptr(),
            Some(std::mem::transmute::<
                unsafe extern "C" fn(*mut WebKitUserContentManager, *mut JSCValue, gpointer),
                unsafe extern "C" fn(),
            >(message)),
            id as isize as gpointer,
            None,
            0,
        );
        if handler == 0 {
            webkit_user_script_unref(script.as_ptr());
            return None;
        }
        if webkit_user_content_manager_register_script_message_handler(
            manager.as_ptr(),
            c"sharpite".as_ptr(),
            null(),
        ) == 0
        {
            g_signal_handler_disconnect(manager.as_ptr().cast(), handler);
            webkit_user_script_unref(script.as_ptr());
            return None;
        }
        webkit_user_content_manager_add_script(manager.as_ptr(), script.as_ptr());
        webkit_user_script_unref(script.as_ptr());
        g_object_ref(manager.as_ptr().cast());
        Some(Self {
            manager,
            handler,
            document: RefCell::new(None),
        })
    }

    pub(super) fn retire(&self) {
        self.document.take();
    }

    pub(super) fn document_token(&self, uri: &CStr) -> Option<CString> {
        let state = self.document.borrow();
        let document = state
            .as_ref()
            .filter(|document| document.uri.as_c_str() == uri)?;
        Some(document.token.clone())
    }

    pub(super) unsafe fn commit(&self, uri: &CStr) {
        self.retire();
        let uuid = g_uuid_string_random();
        if uuid.is_null() {
            return;
        }
        let token = CStr::from_ptr(uuid).to_owned();
        g_free(uuid.cast());
        if let Some(cancel) = NonNull::new(g_cancellable_new()) {
            self.document.replace(Some(Document {
                uri: uri.to_owned(),
                token,
                cancel,
                stage: Stage::Committed,
            }));
        }
    }

    pub(super) unsafe fn install(&self, view: *mut WebKitWebView, id: i32, uri: &CStr) {
        let mut state = self.document.borrow_mut();
        let Some(document) = state.as_mut() else {
            return;
        };
        if document.stage != Stage::Committed || document.uri.as_c_str() != uri {
            return;
        }
        document.stage = Stage::Binding;
        let js = connect_script(document, false);
        let cancel = document.cancel.as_ptr();
        drop(state);
        evaluate(view, &js, cancel, Some(bound), id as isize as gpointer);
    }

    pub(super) unsafe fn release(
        &self,
        view: *mut WebKitWebView,
        id: i32,
        uri: &CStr,
        token: &CStr,
    ) {
        let mut state = self.document.borrow_mut();
        let Some(document) = state.as_mut() else {
            return;
        };
        if document.stage != Stage::Binding
            || document.uri.as_c_str() != uri
            || document.token.as_c_str() != token
        {
            return;
        }
        document.stage = Stage::Releasing;
        let js = connect_script(document, true);
        let cancel = document.cancel.as_ptr();
        drop(state);
        evaluate(view, &js, cancel, Some(released), id as isize as gpointer);
    }

    pub(super) fn released(&self, uri: &CStr, token: &CStr) -> bool {
        let mut state = self.document.borrow_mut();
        let Some(document) = state.as_mut() else {
            return false;
        };
        if document.stage != Stage::Releasing
            || document.uri.as_c_str() != uri
            || document.token.as_c_str() != token
        {
            return false;
        }
        document.stage = Stage::Ready;
        true
    }

    pub(super) unsafe fn receive(
        &self,
        manager: *mut WebKitUserContentManager,
        uri: &CStr,
        value: *mut JSCValue,
    ) -> Option<CString> {
        let state = self.document.borrow();
        let document = state.as_ref()?;
        if !document.stage.exchanges_messages()
            || document.uri.as_c_str() != uri
            || self.manager.as_ptr() != manager
        {
            return None;
        }
        let envelope = string_value(value)?;
        let bytes = envelope.to_bytes();
        let separator = bytes.iter().position(|byte| *byte == b'\n')?;
        if &bytes[..separator] != document.token.to_bytes() {
            return None;
        }
        CString::new(&bytes[separator + 1..]).ok()
    }

    pub(super) unsafe fn send(&self, view: *mut WebKitWebView, uri: &CStr, message: &CStr) {
        let state = self.document.borrow();
        let Some(document) = state.as_ref() else {
            return;
        };
        if !document.stage.exchanges_messages() || document.uri.as_c_str() != uri {
            return;
        }
        let mut js = b"if(globalThis===globalThis.top&&location.href===".to_vec();
        quote(&mut js, &document.uri);
        js.extend_from_slice(b"&&globalThis.__sharpiteGtk4Document===");
        quote(&mut js, &document.token);
        js.extend_from_slice(
            b"&&typeof globalThis.__sharpiteReceive==='function')globalThis.__sharpiteReceive(",
        );
        quote(&mut js, message);
        js.extend_from_slice(b")");
        let cancel = document.cancel.as_ptr();
        drop(state);
        evaluate(view, &js, cancel, None, null_mut());
    }
}

fn connect_script(document: &Document, release: bool) -> Vec<u8> {
    let mut js = b"globalThis===globalThis.top&&location.href===".to_vec();
    quote(&mut js, &document.uri);
    js.extend_from_slice(b"&&globalThis.__sharpiteGtk4Connect(");
    quote(&mut js, &document.token);
    js.extend_from_slice(if release { b",true)" } else { b",false)" });
    js
}

impl Drop for Channel {
    fn drop(&mut self) {
        self.retire();
        unsafe {
            g_signal_handler_disconnect(self.manager.as_ptr().cast(), self.handler);
            webkit_user_content_manager_unregister_script_message_handler(
                self.manager.as_ptr(),
                c"sharpite".as_ptr(),
                null(),
            );
            g_object_unref(self.manager.as_ptr().cast());
        }
    }
}

fn quote(js: &mut Vec<u8>, value: &CStr) {
    js.push(b'"');
    for &byte in value.to_bytes() {
        match byte {
            b'\\' | b'"' => js.extend_from_slice(&[b'\\', byte]),
            0..=31 => {
                let hex = b"0123456789abcdef";
                js.extend_from_slice(b"\\u00");
                js.extend_from_slice(&[hex[(byte >> 4) as usize], hex[(byte & 15) as usize]]);
            }
            _ => js.push(byte),
        }
    }
    js.push(b'"');
}

unsafe fn evaluate(
    view: *mut WebKitWebView,
    js: &[u8],
    cancel: *mut GCancellable,
    callback: GAsyncReadyCallback,
    data: gpointer,
) {
    webkit_web_view_evaluate_javascript(
        view,
        js.as_ptr().cast(),
        js.len() as gssize,
        null(),
        null(),
        cancel,
        callback,
        data,
    );
}

unsafe fn string_value(value: *mut JSCValue) -> Option<CString> {
    if value.is_null() || jsc_value_is_string(value) == 0 {
        return None;
    }
    let bytes = NonNull::new(jsc_value_to_string_as_bytes(value))?;
    let mut length = 0;
    let buffer = g_bytes_get_data(bytes.as_ptr(), &mut length);
    let text = if length == 0 {
        Some(c"".to_owned())
    } else {
        CString::new(std::slice::from_raw_parts(buffer.cast(), length as usize)).ok()
    };
    g_bytes_unref(bytes.as_ptr());
    text
}

unsafe extern "C" fn bound(object: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    connected(object, result, data, false);
}

unsafe extern "C" fn released(object: *mut GObject, result: *mut GAsyncResult, data: gpointer) {
    connected(object, result, data, true);
}

unsafe fn connected(
    object: *mut GObject,
    result: *mut GAsyncResult,
    data: gpointer,
    released: bool,
) {
    let mut error = null_mut();
    let view = object.cast::<WebKitWebView>();
    let value = webkit_web_view_evaluate_javascript_finish(view, result, &mut error);
    if !error.is_null() {
        g_error_free(error);
    }
    if !value.is_null() {
        let token = string_value(value);
        g_object_unref(value.cast());
        if let Some(token) = token {
            host::bridge_connected(data as isize as i32, view, &token, released);
        }
    }
}

unsafe extern "C" fn message(
    manager: *mut WebKitUserContentManager,
    value: *mut JSCValue,
    data: gpointer,
) {
    host::script_message(data as isize as i32, manager, value);
}
