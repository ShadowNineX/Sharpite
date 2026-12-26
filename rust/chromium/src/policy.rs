//! Chromium navigation, resource and permission isolation policy.
use crate::{assets, browser, renderer, wire};
use cef::*;
use std::{collections::BTreeSet, sync::Arc};

const LOCAL_ORIGIN: &str = "https://sharpite.localhost/";
const RESOURCE_SUFFIX: &str = ".sharpite-resource.localhost";

#[derive(Clone)]
struct Rules {
    id: i32,
    remote: bool,
    middleware: bool,
    origin: String,
    allowed: BTreeSet<String>,
    resources: BTreeSet<String>,
    entry: String,
    vite_middleware: bool,
}

fn string(value: &CefStringUserfree) -> String {
    CefString::from(value).to_string()
}
fn without_fragment(url: &str) -> &str {
    url.split('#').next().unwrap_or("")
}

fn remote_origin_allowed(origin: &str) -> bool {
    // CEF has already canonicalized the origin and stripped credentials.
    // IPv6 literals are bracketed, so colons inside them are not ports.
    let Some(authority) = origin
        .strip_prefix("https://")
        .and_then(|value| value.split('/').next())
    else {
        return false;
    };
    let host = if authority.starts_with('[') {
        match authority.find(']') {
            Some(end) => &authority[..=end],
            None => return false,
        }
    } else {
        authority.split(':').next().unwrap_or("")
    };
    !host.is_empty() && host != "sharpite.localhost" && !host.ends_with(RESOURCE_SUFFIX)
}

impl Rules {
    fn allowed(&self, url: &str) -> bool {
        if assets::is_upload(url) {
            return false;
        }
        let origin = renderer::origin(url);
        if origin.is_empty() || origin == assets::FILE_ORIGIN {
            return false;
        }
        if !self.remote {
            return !self.origin.is_empty()
                && origin == self.origin
                && (!self.allowed.is_empty() || without_fragment(url) == self.entry);
        }
        remote_origin_allowed(&origin)
    }
}

/// Immutable per-browser policy, shared by CEF's UI and IO callbacks.
pub struct Policy {
    rules: Arc<Rules>,
}
impl Policy {
    pub fn new(id: i32, options: &DictionaryValue) -> Self {
        let get_bool = |key| options.bool(Some(&CefString::from(key))) != 0;
        let url = string(&options.string(Some(&CefString::from("url"))));
        let remote = get_bool("remote");
        let middleware = get_bool("assetMiddleware");
        let origin = renderer::origin(&url);
        let allowed = renderer::origins(options, "origins");
        let resources = renderer::origins(options, "resourceOrigins");
        let vite_middleware = get_bool("viteAssetMiddleware")
            && middleware
            && !remote
            && origin == LOCAL_ORIGIN
            && allowed.contains(LOCAL_ORIGIN);
        Self {
            rules: Arc::new(Rules {
                id,
                remote,
                middleware,
                origin,
                allowed,
                resources,
                entry: without_fragment(&url).to_owned(),
                vite_middleware,
            }),
        }
    }
    pub fn requests(&self) -> RequestHandler {
        Requests::new(self.rules.clone())
    }
    pub fn permission(&self) -> Option<PermissionHandler> {
        self.rules
            .vite_middleware
            .then(|| Permissions::new(self.rules.clone()))
    }
    pub fn message(
        &self,
        browser: Option<&mut Browser>,
        frame: Option<&mut Frame>,
        source: ProcessId,
        message: Option<&mut ProcessMessage>,
    ) -> i32 {
        let (Some(browser), Some(frame), Some(message)) = (browser, frame, message) else {
            return 0;
        };
        if source != ProcessId::RENDERER
            || string(&message.name()) != "sharpite.post"
            || frame.is_main() == 0
            || frame.is_valid() == 0
        {
            return 0;
        }
        let Some(mut current) = browser::current(self.rules.id) else {
            return 0;
        };
        if browser.is_same(Some(&mut current)) == 0 {
            return 0;
        }
        let Some(main) = browser.main_frame() else {
            return 0;
        };
        if string(&frame.identifier()) != string(&main.identifier()) {
            return 0;
        }
        let url = string(&frame.url());
        if !self.rules.allowed.contains(&renderer::origin(&url)) {
            return 0;
        }
        let Some(args) = message.argument_list() else {
            return 0;
        };
        if args.size() != 1 || args.get_type(0) != ValueType::STRING {
            return 0;
        }
        let value = string(&args.string(0));
        wire::emit(wire::MESSAGE, self.rules.id, &value, url.into_bytes(), 0);
        1
    }
}

wrap_permission_handler! {
    struct Permissions {
        rules: Arc<Rules>,
    }
    impl PermissionHandler {
        fn on_show_permission_prompt(
            &self,
            _browser: Option<&mut Browser>,
            _prompt: u64,
            requesting_origin: Option<&CefString>,
            requested: u32,
            callback: Option<&mut PermissionPromptCallback>,
        ) -> i32 {
            if !self.rules.vite_middleware
                || requested != PermissionRequestTypes::LOOPBACK_NETWORK.get_raw() as u32
                || requesting_origin
                    .is_none_or(|value| renderer::origin(&value.to_string()) != LOCAL_ORIGIN)
            {
                return 0;
            }
            let Some(callback) = callback else {
                return 0;
            };
            callback.cont(PermissionRequestResult::ACCEPT);
            1
        }
    }
}

wrap_resource_request_handler! {
    struct Resources {
        rules: Arc<Rules>,
    }
    impl ResourceRequestHandler {
        // cef-rs defaults this callback to RV_CANCEL. The request policy has
        // already disabled network fallback for every intercepted origin.
        fn on_before_resource_load(
            &self,
            _browser: Option<&mut Browser>,
            _frame: Option<&mut Frame>,
            _request: Option<&mut Request>,
            _callback: Option<&mut Callback>,
        ) -> ReturnValue {
            ReturnValue::CONTINUE
        }
        fn resource_handler(
            &self,
            _browser: Option<&mut Browser>,
            _frame: Option<&mut Frame>,
            request: Option<&mut Request>,
        ) -> Option<ResourceHandler> {
            let request = request?;
            let url = string(&request.url());
            let origin = renderer::origin(&url);
            if !self.rules.remote && origin == assets::FILE_ORIGIN {
                return Some(assets::resource(self.rules.id, true, false));
            }
            if !self.rules.remote
                && !self.rules.allowed.is_empty()
                && self.rules.resources.contains(&origin)
            {
                return Some(assets::resource(self.rules.id, false, true));
            }
            if self.rules.remote || self.rules.origin != LOCAL_ORIGIN || origin != LOCAL_ORIGIN {
                return None;
            }
            if self.rules.middleware && !assets::is_binary(&url) {
                return Some(assets::resource(self.rules.id, false, true));
            }
            let method = string(&request.method());
            if method
                != if assets::is_upload(&url) {
                    "POST"
                } else {
                    "GET"
                }
            {
                return None;
            }
            Some(assets::resource(self.rules.id, false, false))
        }
    }
}

wrap_request_handler! {
    struct Requests {
        rules: Arc<Rules>,
    }
    impl RequestHandler {
        fn on_before_browse(
            &self,
            _browser: Option<&mut Browser>,
            frame: Option<&mut Frame>,
            request: Option<&mut Request>,
            _gesture: i32,
            _redirect: i32,
        ) -> i32 {
            let (Some(frame), Some(request)) = (frame, request) else {
                return 1;
            };
            i32::from(frame.is_main() == 0 || !self.rules.allowed(&string(&request.url())))
        }
        fn resource_request_handler(
            &self,
            _browser: Option<&mut Browser>,
            _frame: Option<&mut Frame>,
            request: Option<&mut Request>,
            navigation: i32,
            download: i32,
            _initiator: Option<&CefString>,
            disable: Option<&mut i32>,
        ) -> Option<ResourceRequestHandler> {
            let Some(request) = request else {
                if let Some(disable) = disable {
                    *disable = 1;
                }
                return None;
            };
            let url = string(&request.url());
            let origin = renderer::origin(&url);
            if (navigation != 0 || download != 0)
                && (assets::is_upload(&url) || origin == assets::FILE_ORIGIN)
            {
                if let Some(disable) = disable {
                    *disable = 1;
                }
                return None;
            }
            if download != 0
                || (navigation != 0 && !self.rules.allowed(&url))
                || origin == LOCAL_ORIGIN
                || origin == assets::FILE_ORIGIN
                || self.rules.resources.contains(&origin)
            {
                if let Some(disable) = disable {
                    *disable = 1;
                }
                return Some(Resources::new(self.rules.clone()));
            }
            None
        }
        fn on_render_process_terminated(
            &self,
            _browser: Option<&mut Browser>,
            _status: TerminationStatus,
            _code: i32,
            error: Option<&CefString>,
        ) {
            if !browser::stopping() {
                let error = error.map(ToString::to_string).unwrap_or_default();
                wire::emit(wire::LOST, self.rules.id, &error, Vec::new(), 0);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn remote_origins_exclude_reserved_hosts_and_non_https() {
        assert!(remote_origin_allowed("https://example.test/"));
        assert!(remote_origin_allowed("https://example.test:8443/"));
        assert!(remote_origin_allowed("https://[::1]:8443/"));
        assert!(!remote_origin_allowed("http://example.test/"));
        assert!(!remote_origin_allowed("https://sharpite.localhost:8443/"));
        assert!(!remote_origin_allowed(
            "https://app.sharpite-resource.localhost/"
        ));
        assert!(!remote_origin_allowed("https:///"));
    }

    #[test]
    fn fragment_removal_preserves_query_and_entry_path() {
        assert_eq!(
            "https://example.test/path?x=1",
            without_fragment("https://example.test/path?x=1#hash")
        );
        assert_eq!(
            "https://example.test/",
            without_fragment("https://example.test/")
        );
    }
}
