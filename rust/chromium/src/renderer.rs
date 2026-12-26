//! Renderer bridge and browser-process policy for the Chromium host.
use cef::*;
use std::{cell::RefCell, collections::BTreeSet, rc::Rc as StdRc};

// cef 156.7.0's generated `parse_url` wrapper copies the output structure and
// discards the result. Call its C ABI directly, and clear every returned field.
struct ParsedUrl(cef::sys::_cef_urlparts_t);
impl Default for ParsedUrl {
    fn default() -> Self {
        let mut raw: cef::sys::_cef_urlparts_t = unsafe { std::mem::zeroed() };
        raw.size = std::mem::size_of::<cef::sys::_cef_urlparts_t>();
        Self(raw)
    }
}
impl Drop for ParsedUrl {
    fn drop(&mut self) {
        unsafe {
            for field in [
                &mut self.0.spec,
                &mut self.0.scheme,
                &mut self.0.username,
                &mut self.0.password,
                &mut self.0.host,
                &mut self.0.port,
                &mut self.0.origin,
                &mut self.0.path,
                &mut self.0.query,
                &mut self.0.fragment,
            ] {
                cef::sys::cef_string_utf16_clear(field);
            }
        }
    }
}

/// Returns CEF's canonical origin, or an empty string for invalid/nonstandard URLs.
pub fn origin(url: &str) -> String {
    let input = CefString::from(url);
    let raw: *const cef::sys::cef_string_t = (&input).into();
    let mut parts = ParsedUrl::default();
    if unsafe { cef::sys::cef_parse_url(raw, &mut parts.0) } == 0 {
        return String::new();
    }
    let value = &parts.0.origin;
    if value.str_.is_null() || value.length == 0 {
        return String::new();
    }
    String::from_utf16_lossy(unsafe { std::slice::from_raw_parts(value.str_, value.length) })
}

/// Extracts and canonicalizes an origin list in the browser's extra info.
pub fn origins(options: &DictionaryValue, key: &str) -> BTreeSet<String> {
    let mut allowed = BTreeSet::new();
    if let Some(list) = options.list(Some(&CefString::from(key))) {
        for i in 0..list.size() {
            let item = list.string(i);
            let text = CefString::from(&item).to_string();
            let value = origin(&text);
            if !value.is_empty() {
                allowed.insert(value);
            }
        }
    }
    allowed
}

struct Bridge {
    browser: Browser,
    script: StdRc<CefString>,
    allowed: BTreeSet<String>,
    context: Option<V8Context>,
    receive: Option<V8Value>,
}
type Bridges = StdRc<RefCell<Vec<Bridge>>>;
fn find(bridges: &Bridges, browser: &mut Browser) -> Option<usize> {
    bridges
        .borrow()
        .iter()
        .position(|entry| entry.browser.is_same(Some(browser)) != 0)
}

wrap_v8_handler! {
    struct Post;
    impl V8Handler {
        fn execute(
            &self,
            _name: Option<&CefString>,
            _object: Option<&mut V8Value>,
            arguments: Option<&[Option<V8Value>]>,
            _retval: Option<&mut Option<V8Value>>,
            _exception: Option<&mut CefString>,
        ) -> i32 {
            let Some(frame) = v8_context_get_current_context().and_then(|context| context.frame())
            else {
                return 1;
            };
            if frame.is_main() == 0 {
                return 1;
            }
            let Some(value) = arguments
                .filter(|args| args.len() == 1)
                .and_then(|args| args[0].as_ref())
                .filter(|value| value.is_string() != 0)
            else {
                return 1;
            };
            let text = value.string_value();
            let raw: Option<&cef::sys::cef_string_t> = (&text).into();
            if raw.is_some_and(|text| text.length > 2_000_000) {
                return 1;
            }
            let value = CefString::from(&text);
            if let Some(mut message) = process_message_create(Some(&CefString::from("sharpite.post"))) {
                if let Some(args) = message.argument_list() {
                    args.set_string(0, Some(&value));
                    frame.send_process_message(ProcessId::BROWSER, Some(&mut message));
                }
            }
            1
        }
    }
}

wrap_browser_process_handler! {
    struct BrowserHandler;
    impl BrowserProcessHandler {
        fn on_already_running_app_relaunch(
            &self,
            _command: Option<&mut CommandLine>,
            _directory: Option<&CefString>,
        ) -> i32 {
            1
        }
    }
}

wrap_render_process_handler! {
    struct RenderHandler {
        bridges: Bridges,
    }
    impl RenderProcessHandler {
        fn on_browser_created(
            &self,
            browser: Option<&mut Browser>,
            info: Option<&mut DictionaryValue>,
        ) {
            let (Some(browser), Some(info)) = (browser, info) else {
                return;
            };
            let key = CefString::from("bridge");
            if info.has_key(Some(&key)) == 0 {
                return;
            }
            let script = StdRc::new(CefString::from(&info.string(Some(&key))));
            let allowed = origins(info, "origins");
            self.bridges.borrow_mut().push(Bridge {
                browser: browser.clone(),
                script,
                allowed,
                context: None,
                receive: None,
            });
        }
        fn on_browser_destroyed(&self, browser: Option<&mut Browser>) {
            let Some(browser) = browser else {
                return;
            };
            if let Some(index) = find(&self.bridges, browser) {
                let removed = { self.bridges.borrow_mut().remove(index) };
                drop(removed);
            }
        }
        fn on_context_created(
            &self,
            browser: Option<&mut Browser>,
            frame: Option<&mut Frame>,
            context: Option<&mut V8Context>,
        ) {
            let (Some(browser), Some(frame), Some(context)) = (browser, frame, context) else {
                return;
            };
            if frame.is_main() == 0 {
                return;
            }
            let Some(index) = find(&self.bridges, browser) else {
                return;
            };
            let address = CefString::from(&frame.url()).to_string();
            let frame_origin = origin(&address);
            let script = {
                let entries = self.bridges.borrow();
                if !entries[index].allowed.contains(&frame_origin) {
                    return;
                }
                entries[index].script.clone()
            };
            let Some(global) = context.global() else {
                return;
            };
            let mut post = Post::new();
            let Some(mut function) =
                v8_value_create_function(Some(&CefString::from("__sharpitePost")), Some(&mut post))
            else {
                return;
            };
            global.set_value_bykey(
                Some(&CefString::from("__sharpitePost")),
                Some(&mut function),
                cef::sys::cef_v8_propertyattribute_t::V8_PROPERTY_ATTRIBUTE_READONLY.into(),
            );
            let mut result = None;
            let mut error = None;
            if context.eval(
                Some(script.as_ref()),
                Some(&CefString::from("sharpite://bridge")),
                1,
                Some(&mut result),
                Some(&mut error),
            ) == 0
            {
                if let Some(error) = error {
                    eprintln!(
                        "Sharpite bridge initialization failed at line {}",
                        error.line_number()
                    );
                }
                return;
            }
            let receive = global.value_bykey(Some(&CefString::from("__sharpiteReceive")));
            if let Some(index) = find(&self.bridges, browser) {
                let (old_context, old_receive) = {
                    let mut entries = self.bridges.borrow_mut();
                    (
                        entries[index].context.replace(context.clone()),
                        std::mem::replace(&mut entries[index].receive, receive),
                    )
                };
                drop((old_context, old_receive));
            }
        }
        fn on_context_released(
            &self,
            browser: Option<&mut Browser>,
            _frame: Option<&mut Frame>,
            context: Option<&mut V8Context>,
        ) {
            let (Some(browser), Some(context)) = (browser, context) else {
                return;
            };
            let Some(index) = find(&self.bridges, browser) else {
                return;
            };
            let stored = self.bridges.borrow()[index].context.clone();
            let same = stored
                .as_ref()
                .is_some_and(|stored| stored.is_same(Some(context)) != 0);
            if same {
                let old = {
                    let mut entries = self.bridges.borrow_mut();
                    (entries[index].context.take(), entries[index].receive.take())
                };
                drop(old);
            }
        }
        fn on_process_message_received(
            &self,
            browser: Option<&mut Browser>,
            frame: Option<&mut Frame>,
            source: ProcessId,
            message: Option<&mut ProcessMessage>,
        ) -> i32 {
            let (Some(browser), Some(frame), Some(message)) = (browser, frame, message) else {
                return 0;
            };
            if source != ProcessId::BROWSER
                || frame.is_main() == 0
                || CefString::from(&message.name()).to_string() != "sharpite.send"
            {
                return 0;
            }
            let Some(index) = find(&self.bridges, browser) else {
                return 0;
            };
            let Some(mut context) = frame.v8_context() else {
                return 1;
            };
            let (stored, receive) = {
                let entries = self.bridges.borrow();
                (
                    entries[index].context.clone(),
                    entries[index].receive.clone(),
                )
            };
            let same = stored
                .as_ref()
                .is_some_and(|stored| stored.is_same(Some(&mut context)) != 0);
            if same && context.enter() != 0 {
                if let Some(receive) = receive.filter(|value| value.is_function() != 0) {
                    if let Some(args) = message.argument_list() {
                        let text = CefString::from(&args.string(0));
                        let value = v8_value_create_string(Some(&text));
                        receive.execute_function(None, Some(&[value]));
                    }
                }
                context.exit();
            }
            1
        }
    }
}

wrap_app! {
    struct ChromiumApp {
        render: RenderProcessHandler,
        browser: BrowserProcessHandler,
    }
    impl App {
        fn render_process_handler(&self) -> Option<RenderProcessHandler> {
            Some(self.render.clone())
        }
        fn browser_process_handler(&self) -> Option<BrowserProcessHandler> {
            Some(self.browser.clone())
        }
        fn on_before_command_line_processing(
            &self,
            process_type: Option<&CefString>,
            command: Option<&mut CommandLine>,
        ) {
            if process_type.is_some_and(|value| !value.as_slice().unwrap_or(&[]).is_empty()) {
                return;
            }
            let Some(command) = command else {
                return;
            };
            for switch in [
                "disable-background-networking",
                "disable-component-update",
                "disable-sync",
                "disable-back-forward-cache",
            ] {
                command.append_switch(Some(&CefString::from(switch)));
            }
            #[cfg(target_os = "linux")]
            {
                let platform =
                    if std::env::var_os("SHARPITE_CEF_WAYLAND").is_some_and(|value| value == "1") {
                        "wayland"
                    } else {
                        "x11"
                    };
                command.append_switch_with_value(
                    Some(&CefString::from("ozone-platform")),
                    Some(&CefString::from(platform)),
                );
            }
        }
    }
}

/// Creates the CEF app with renderer and browser-process handlers.
pub fn app() -> App {
    ChromiumApp::new(
        RenderHandler::new(StdRc::new(RefCell::new(Vec::new()))),
        BrowserHandler::new(),
    )
}
