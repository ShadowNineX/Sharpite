use crate::{browser, policy::Policy, wayland::Surface, wire};
use cef::*;
use std::sync::Arc;

pub fn new(
    id: i32,
    parent: usize,
    options: &DictionaryValue,
    surface: Option<Surface>,
    report_title: bool,
) -> Client {
    DesktopClient::new(
        id,
        parent,
        Arc::new(Policy::new(id, options)),
        surface,
        report_title,
    )
}

wrap_client! {
    struct DesktopClient {
        id: i32,
        parent: usize,
        policy: Arc<Policy>,
        surface: Option<Surface>,
        report_title: bool,
    }
    impl Client {
        fn life_span_handler(&self) -> Option<LifeSpanHandler> {
            Some(Lifetime::new(self.id, self.parent))
        }
        fn load_handler(&self) -> Option<LoadHandler> {
            Some(Loading::new(self.id))
        }
        fn display_handler(&self) -> Option<DisplayHandler> {
            (self.report_title || self.surface.is_some())
                .then(|| Display::new(self.id, self.surface.clone(), self.report_title))
        }
        fn render_handler(&self) -> Option<RenderHandler> {
            self.surface.as_ref().map(Surface::render_handler)
        }
        fn request_handler(&self) -> Option<RequestHandler> {
            Some(self.policy.requests())
        }
        fn permission_handler(&self) -> Option<PermissionHandler> {
            self.policy.permission()
        }
        fn on_process_message_received(
            &self,
            browser: Option<&mut Browser>,
            frame: Option<&mut Frame>,
            source: ProcessId,
            message: Option<&mut ProcessMessage>,
        ) -> i32 {
            self.policy.message(browser, frame, source, message)
        }
    }
}

wrap_display_handler! {
    struct Display {
        id: i32,
        surface: Option<Surface>,
        report_title: bool,
    }
    impl DisplayHandler {
        fn on_title_change(&self, _browser: Option<&mut Browser>, title: Option<&CefString>) {
            if self.report_title {
                let title = title.map(ToString::to_string).unwrap_or_default();
                wire::signal(wire::DOCUMENT_TITLE_CHANGED, self.id, &title);
            }
        }
        fn on_cursor_change(
            &self,
            _browser: Option<&mut Browser>,
            _cursor: CursorHandle,
            kind: CursorType,
            _info: Option<&CursorInfo>,
        ) -> i32 {
            self.surface.as_ref().map_or(0, |surface| surface.cursor_changed(kind))
        }
    }
}

#[cfg(test)]
#[test]
fn title_events_require_host_opt_in_without_affecting_wayland_cursor() {
    let title = CefString::from("窓 📄");
    let legacy = Display::new(1, Some(Surface::new(1, 100, 100, 1)), false);
    legacy.on_title_change(None, Some(&title));
    let current = Display::new(2, None, true);
    current.on_title_change(None, Some(&title));
    let null_cursor = CursorHandle::default();
    assert_eq!(
        legacy.on_cursor_change(None, null_cursor, CursorType::HAND, None),
        1
    );
    assert_eq!(
        current.on_cursor_change(None, null_cursor, CursorType::HAND, None),
        0
    );
    wire::SENT.with_borrow_mut(|out| {
        let packets = std::mem::take(out);
        assert_eq!(packets.len(), 2);
        assert_eq!(
            packets[0],
            wire::Frame {
                kind: wire::DOCUMENT_TITLE_CHANGED,
                window: 2,
                text: "窓 📄".into(),
                ..wire::Frame::default()
            }
        );
        assert_eq!(
            packets[1],
            wire::Frame {
                kind: wire::CURSOR,
                window: 1,
                text: "pointer".into(),
                ..wire::Frame::default()
            }
        );
    });
}

wrap_life_span_handler! {
    struct Lifetime {
        id: i32,
        parent: usize,
    }
    impl LifeSpanHandler {
        fn on_before_popup(
            &self,
            _browser: Option<&mut Browser>,
            _frame: Option<&mut Frame>,
            _id: i32,
            _url: Option<&CefString>,
            _name: Option<&CefString>,
            _disposition: WindowOpenDisposition,
            _gesture: i32,
            _features: Option<&PopupFeatures>,
            _info: Option<&mut WindowInfo>,
            _client: Option<&mut Option<Client>>,
            _settings: Option<&mut BrowserSettings>,
            _extra: Option<&mut Option<DictionaryValue>>,
            _disable: Option<&mut i32>,
        ) -> i32 {
            1
        }
        fn on_after_created(&self, browser: Option<&mut Browser>) {
            if let Some(b) = browser {
                browser::created(self.id, self.parent, b.clone())
            }
        }
        fn do_close(&self, browser: Option<&mut Browser>) -> i32 {
            browser::detach(self.id, browser)
        }
        fn on_before_close(&self, _browser: Option<&mut Browser>) {
            browser::closed(self.id);
        }
    }
}

fn notify(id: i32, frame: Option<&mut Frame>, kind: i32) {
    if let Some(frame) = frame.filter(|f| f.is_main() != 0) {
        wire::signal(kind, id, &CefString::from(&frame.url()).to_string());
    }
}

wrap_load_handler! {
    struct Loading {
        id: i32,
    }
    impl LoadHandler {
        fn on_load_start(
            &self,
            _browser: Option<&mut Browser>,
            frame: Option<&mut Frame>,
            _transition: TransitionType,
        ) {
            notify(self.id, frame, wire::COMMITTED);
        }
        fn on_load_end(&self, _browser: Option<&mut Browser>, frame: Option<&mut Frame>, _status: i32) {
            notify(self.id, frame, wire::READY);
        }
        fn on_load_error(
            &self,
            _browser: Option<&mut Browser>,
            frame: Option<&mut Frame>,
            code: Errorcode,
            error: Option<&CefString>,
            _url: Option<&CefString>,
        ) {
            if frame.is_some_and(|f| f.is_main() != 0) && code != Errorcode::ABORTED {
                wire::signal(
                    wire::PROVISIONAL,
                    self.id,
                    &error.map(ToString::to_string).unwrap_or_default(),
                );
            }
        }
        fn on_loading_state_change(
            &self,
            _browser: Option<&mut Browser>,
            _loading: i32,
            back: i32,
            forward: i32,
        ) {
            wire::emit(
                wire::HISTORY,
                self.id,
                "",
                Vec::new(),
                (back != 0) as i32 | (((forward != 0) as i32) << 1),
            );
        }
    }
}
