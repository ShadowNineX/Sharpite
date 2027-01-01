use super::*;
use windows::Win32::UI::WindowsAndMessaging::{GetWindowLongW, GWL_STYLE, WS_CHILD};

#[derive(Clone, Copy, Default)]
pub(super) struct Handlers {
    navigating: i64,
    completed: i64,
    content: i64,
    message: i64,
    popup: i64,
    resource: i64,
    process: i64,
    history: i64,
    zoom: i64,
    title: Option<i64>,
    permission: Option<i64>,
    download: Option<i64>,
    escape: Option<i64>,
}

impl Handlers {
    pub(super) unsafe fn detach(self, web: &ICoreWebView2, controller: &ICoreWebView2Controller) {
        let _ = web.remove_NavigationStarting(self.navigating);
        let _ = web.remove_NavigationCompleted(self.completed);
        let _ = web.remove_ContentLoading(self.content);
        let _ = web.remove_WebMessageReceived(self.message);
        let _ = web.remove_NewWindowRequested(self.popup);
        let _ = web.remove_WebResourceRequested(self.resource);
        let _ = web.remove_ProcessFailed(self.process);
        let _ = web.remove_HistoryChanged(self.history);
        let _ = controller.remove_ZoomFactorChanged(self.zoom);
        if let Some(token) = self.escape {
            let _ = controller.remove_AcceleratorKeyPressed(token);
        }
        if let Some(token) = self.title {
            let _ = web.remove_DocumentTitleChanged(token);
        }
        if let Some(token) = self.permission {
            let _ = web.remove_PermissionRequested(token);
        }
        if let Some(token) = self.download {
            if let Ok(web) = web.cast::<ICoreWebView2_4>() {
                let _ = web.remove_DownloadStarting(token);
            }
        }
    }
}

pub(super) unsafe fn install(
    w: &Rc<Window>,
    env: &ICoreWebView2Environment,
    c: ICoreWebView2Controller,
) -> std::result::Result<(), &'static str> {
    w.controller.replace(Some(c.clone()));
    if w.drops.get()
        && c.cast::<ICoreWebView2Controller4>()
            .and_then(|d| d.SetAllowExternalDrop(false))
            .is_err()
    {
        w.drops.set(false);
        return Err("WebView2 file drop support unavailable");
    }
    let web = c
        .CoreWebView2()
        .map_err(|_| "WebView2 initialization failed")?;
    if w.in_private {
        let mut enabled = BOOL(0);
        let profile = web
            .cast::<ICoreWebView2_13>()
            .and_then(|web| web.Profile())
            .map_err(|_| "WebView2 could not verify the InPrivate profile")?;
        profile
            .IsInPrivateModeEnabled(&mut enabled)
            .map_err(|_| "WebView2 could not verify the InPrivate profile")?;
        if !enabled.as_bool() {
            return Err("WebView2 did not initialize an InPrivate profile");
        }
        if let Some(expected) = &w.private_profile {
            let actual = string(|value| profile.ProfileName(value))
                .map_err(|_| "WebView2 could not verify the isolated InPrivate profile name")?;
            if expected != actual.as_str() {
                return Err("WebView2 did not retain the isolated InPrivate profile name");
            }
        }
    }
    if !w.user_agent.is_empty() {
        let settings = web
            .Settings()
            .and_then(|settings| settings.cast::<ICoreWebView2Settings2>())
            .map_err(|_| "WebView2 user agent controls are unavailable")?;
        settings
            .SetUserAgent(&w.user_agent)
            .map_err(|_| "WebView2 could not set the user agent")?;
        let value = string(|value| settings.UserAgent(value))
            .map_err(|_| "WebView2 could not verify the user agent")?;
        if w.user_agent != value.as_str() {
            return Err("WebView2 did not retain the requested user agent");
        }
    }
    if w.disable_javascript {
        let settings = web
            .Settings()
            .map_err(|_| "WebView2 JavaScript controls are unavailable")?;
        settings
            .SetIsScriptEnabled(false)
            .map_err(|_| "WebView2 could not disable page JavaScript")?;
        let mut enabled = BOOL(1);
        settings
            .IsScriptEnabled(&mut enabled)
            .map_err(|_| "WebView2 could not verify the page JavaScript setting")?;
        if enabled.as_bool() {
            return Err("WebView2 page JavaScript is still enabled");
        }
    }
    if w.disable_general_autofill {
        let settings = web
            .Settings()
            .and_then(|settings| settings.cast::<ICoreWebView2Settings4>())
            .map_err(|_| "WebView2 general autofill controls are unavailable")?;
        settings
            .SetIsGeneralAutofillEnabled(false)
            .map_err(|_| "WebView2 could not disable general autofill")?;
        let mut enabled = BOOL(1);
        settings
            .IsGeneralAutofillEnabled(&mut enabled)
            .map_err(|_| "WebView2 could not verify the general autofill setting")?;
        if enabled.as_bool() {
            return Err("WebView2 general autofill is still enabled");
        }
    }
    if w.disable_zoom_controls {
        let settings = web
            .Settings()
            .map_err(|_| "WebView2 zoom controls are unavailable")?;
        settings
            .SetIsZoomControlEnabled(false)
            .map_err(|_| "WebView2 could not disable browser zoom controls")?;
        let mut enabled = BOOL(1);
        settings
            .IsZoomControlEnabled(&mut enabled)
            .map_err(|_| "WebView2 could not verify browser zoom controls")?;
        if enabled.as_bool() {
            return Err("WebView2 browser zoom controls are still enabled");
        }
    }
    if w.disable_browser_accelerator_keys {
        let settings = web
            .Settings()
            .and_then(|settings| settings.cast::<ICoreWebView2Settings3>())
            .map_err(|_| "WebView2 browser accelerator controls are unavailable")?;
        settings
            .SetAreBrowserAcceleratorKeysEnabled(false)
            .map_err(|_| "WebView2 could not disable browser accelerator keys")?;
        let mut enabled = BOOL(1);
        settings
            .AreBrowserAcceleratorKeysEnabled(&mut enabled)
            .map_err(|_| "WebView2 could not verify browser accelerator keys")?;
        if enabled.as_bool() {
            return Err("WebView2 browser accelerator keys are still enabled");
        }
    }
    if let Some(requested) = w.swipe_navigation {
        let settings = web
            .Settings()
            .and_then(|settings| settings.cast::<ICoreWebView2Settings6>())
            .map_err(|_| "WebView2 swipe navigation controls are unavailable")?;
        settings
            .SetIsSwipeNavigationEnabled(requested)
            .map_err(|_| "WebView2 could not set swipe navigation")?;
        let mut actual = BOOL::default();
        settings
            .IsSwipeNavigationEnabled(&mut actual)
            .map_err(|_| "WebView2 could not verify swipe navigation")?;
        if actual.as_bool() != requested {
            return Err("WebView2 did not retain the requested swipe navigation setting");
        }
    }
    if let Some(requested) = w.password_autosave {
        let settings = web
            .Settings()
            .and_then(|settings| settings.cast::<ICoreWebView2Settings4>())
            .map_err(|_| "WebView2 password saving controls are unavailable")?;
        settings
            .SetIsPasswordAutosaveEnabled(requested)
            .map_err(|_| "WebView2 could not set password saving")?;
        let mut actual = BOOL::default();
        settings
            .IsPasswordAutosaveEnabled(&mut actual)
            .map_err(|_| "WebView2 could not verify password saving")?;
        if actual.as_bool() != requested {
            return Err("WebView2 did not retain the requested password saving setting");
        }
    }
    let mut handlers = Handlers::default();
    if w.disable_downloads || w.download_policy.is_some() {
        let web4 = web
            .cast::<ICoreWebView2_4>()
            .map_err(|_| "WebView2 download controls are unavailable")?;
        let mut token = 0;
        let weak = Rc::downgrade(w);
        web4.add_DownloadStarting(
            &wv::DownloadStartingEventHandler::create(Box::new(move |_, args| {
                let args = args.ok_or(E_POINTER)?;
                let Some(w) = weak.upgrade().filter(|w| w.active()) else { return args.SetCancel(true) };
                if w.disable_downloads { args.SetCancel(true) }
                else { downloads::start(&w, &args) }
            })), &mut token,
        )
        .map_err(|_| "WebView2 could not register the download blocker")?;
        handlers.download = Some(token);
        w.handlers.set(handlers);
    }
    // A configured blocker must also protect navigation requested by the host.
    w.web.replace(Some(web.clone()));
    if w.transparent {
        c.cast::<ICoreWebView2Controller2>()
            .and_then(|c| c.SetDefaultBackgroundColor(COREWEBVIEW2_COLOR::default()))
            .map_err(|_| "WebView2 transparent background unavailable")?;
    }
    let url = w.url.to_string_lossy();
    if let Some(requested) = w.non_client_regions {
        let settings = web
            .Settings()
            .and_then(|settings| settings.cast::<ICoreWebView2Settings9>())
            .map_err(|_| "WebView2 native CSS drag regions are unavailable")?;
        settings
            .SetIsNonClientRegionSupportEnabled(requested)
            .map_err(|_| "WebView2 could not set native CSS drag region support")?;
        let mut actual = BOOL::default();
        settings
            .IsNonClientRegionSupportEnabled(&mut actual)
            .map_err(|_| "WebView2 could not verify native CSS drag region support")?;
        if actual.as_bool() != requested {
            return Err("WebView2 did not retain the requested native CSS drag region setting");
        }
    } else if w.borderless
        && w.composition_input.borrow().is_none()
        && (url.starts_with("https://sharpite.localhost/") || url.starts_with("http://127.0.0.1:"))
    {
        let _ = web
            .Settings()
            .and_then(|s| s.cast::<ICoreWebView2Settings9>())
            .and_then(|s| s.SetIsNonClientRegionSupportEnabled(true));
    }
    c.SetBounds(w.bounds.get())
        .map_err(|_| "WebView2 bounds unavailable")?;
    // A borrowed child's ancestor may be hidden during controller creation.
    // Request visibility explicitly and let Win32 enforce all ancestor visibility.
    if GetWindowLongW(w.hwnd, GWL_STYLE) as u32 & WS_CHILD.0 != 0 {
        c.SetIsVisible(true)
            .map_err(|_| "WebView2 child visibility unavailable")?;
    }
    let result = register(w, &web, &c, env, &mut handlers);
    w.handlers.set(handlers);
    result.map_err(|_| "WebView2 event registration failed")?;
    if w.disable_javascript || w.script.is_empty() {
        web.Navigate(&w.url)
            .map_err(|_| "WebView2 navigation failed")?;
    } else {
        let target = Rc::downgrade(w);
        let handler = wv::AddScriptToExecuteOnDocumentCreatedCompletedHandler::create(Box::new(
            move |result, _| {
                if let Some(w) = target.upgrade().filter(|w| w.active()) {
                    if result.is_err() {
                        w.error("WebView2 script registration failed");
                    } else if let Some(web) = w.web() {
                        if web.Navigate(&w.url).is_err() {
                            w.error("WebView2 navigation failed");
                        }
                    }
                }
                Ok(())
            },
        ));
        web.AddScriptToExecuteOnDocumentCreated(&w.script, &handler)
            .map_err(|_| "WebView2 script registration failed")?;
    }
    Ok(())
}

unsafe fn register(
    window: &Rc<Window>,
    web: &ICoreWebView2,
    c: &ICoreWebView2Controller,
    env: &ICoreWebView2Environment,
    h: &mut Handlers,
) -> Result<()> {
    // Weak captures avoid a controller -> event handler -> controller cycle.
    // In particular a queued event cannot target a newly reused window ID.
    macro_rules! callback {
        ($name:ident, |$w:ident, $sender:ident, $args:ident| $body:block) => {{
            let listener=Rc::downgrade(window);
            wv::$name::create(Box::new(move |$sender,$args| {
                let Some($w)=listener.upgrade().filter(|w|w.active()) else {return Ok(())};
                $body
                Ok(())
            }))
        }}
    }
    if window.emit(SP_PERMISSION, "enabled", "") == 1 && window.active() {
        let mut token = 0;
        web.add_PermissionRequested(
            &callback!(PermissionRequestedEventHandler, |w, _sender, args| {
                let a = args.ok_or(E_POINTER)?;
                let mut kind = COREWEBVIEW2_PERMISSION_KIND::default();
                if a.PermissionKind(&mut kind).is_err() {
                    a.SetState(COREWEBVIEW2_PERMISSION_STATE_DENY)?;
                    return Ok(());
                }
                if let Some(kind) = permission_kind(kind) {
                    let uri = string(|p| a.Uri(p)).unwrap_or_default();
                    let mut decision = if uri.is_empty() {
                        2
                    } else {
                        w.emit(SP_PERMISSION, kind, &uri)
                    };
                    if !w.active() {
                        decision = 2;
                    }
                    if decision != 0 {
                        let transient = a
                            .cast::<ICoreWebView2PermissionRequestedEventArgs3>()
                            .and_then(|a| a.SetSavesInProfile(false))
                            .is_ok();
                        let state = permission_state(decision, transient && w.active());
                        a.SetState(state)?;
                    }
                }
            }),
            &mut token,
        )?;
        h.permission = Some(token);
    }
    web.add_HistoryChanged(
        &callback!(HistoryChangedEventHandler, |w, _sender, _args| {
            w.emit(SP_WINDOW_CHANGED, "", "");
        }),
        &mut h.history,
    )?;
    c.add_ZoomFactorChanged(
        &callback!(ZoomFactorChangedEventHandler, |w, _sender, _args| {
            w.emit(SP_WINDOW_CHANGED, "", "");
        }),
        &mut h.zoom,
    )?;
    let mut title_token = 0;
    h.escape = transient_escape::register(window, c)?;
    if web
        .add_DocumentTitleChanged(
            &callback!(DocumentTitleChangedEventHandler, |w, sender, _args| {
                let web = sender.ok_or(E_POINTER)?;
                if let Ok(title) = string(|value| web.DocumentTitle(value)) {
                    w.emit(SP_DOCUMENT_TITLE_CHANGED, &title, "");
                }
            }),
            &mut title_token,
        )
        .is_ok()
    {
        h.title = Some(title_token);
    }
    web.add_ProcessFailed(
        &callback!(ProcessFailedEventHandler, |w, _sender, args| {
            let mut kind = COREWEBVIEW2_PROCESS_FAILED_KIND::default();
            args.ok_or(E_POINTER)?.ProcessFailedKind(&mut kind)?;
            if matches!(
                kind,
                COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED
                    | COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED
            ) {
                w.emit(SP_PROCESS_LOST, "WebView2 process exited", "");
            }
        }),
        &mut h.process,
    )?;
    web.add_NavigationStarting(
        &callback!(NavigationStartingEventHandler, |w, _sender, args| {
            let a = args.ok_or(E_POINTER)?;
            let mut id = 0;
            let uri = string(|p| a.Uri(p));
            if a.NavigationId(&mut id).is_err()
                || uri.is_err()
                || w.emit(SP_NAVIGATING, &uri.unwrap_or_default(), "") != 0
            {
                w.denied.borrow_mut().insert(id);
                a.SetCancel(true)?;
            } else {
                w.latest.set(id);
            }
        }),
        &mut h.navigating,
    )?;
    web.add_ContentLoading(
        &callback!(ContentLoadingEventHandler, |w, sender, args| {
            let a = args.ok_or(E_POINTER)?;
            let mut id = 0;
            a.NavigationId(&mut id)?;
            if id == w.latest.get() && !w.denied.borrow().contains(&id) {
                let mut error = BOOL::default();
                a.IsErrorPage(&mut error)?;
                w.committed.set(id);
                w.error_page.set(error.as_bool());
                let web = sender.ok_or(E_POINTER)?;
                let uri = if error.as_bool() {
                    String::new()
                } else {
                    string(|p| web.Source(p)).unwrap_or_default()
                };
                w.emit(SP_COMMITTED, &uri, "");
            }
        }),
        &mut h.content,
    )?;
    web.add_NavigationCompleted(
        &callback!(NavigationCompletedEventHandler, |w, sender, args| {
            let a = args.ok_or(E_POINTER)?;
            let mut id = 0;
            a.NavigationId(&mut id)?;
            if w.denied.borrow_mut().remove(&id) || id != w.latest.get() {
                return Ok(());
            }
            let mut success = BOOL::default();
            a.IsSuccess(&mut success)?;
            let web = sender.ok_or(E_POINTER)?;
            let uri = string(|p| web.Source(p)).unwrap_or_default();
            let committed = id == w.committed.get();
            let mut status = 0;
            let response = committed
                && !w.error_page.get()
                && a.cast::<ICoreWebView2NavigationCompletedEventArgs2>()
                    .and_then(|a| a.HttpStatusCode(&mut status))
                    .is_ok()
                && usable_document(status, &uri);
            if success.as_bool() || response {
                w.emit(SP_READY, &uri, "");
            } else {
                let mut error = COREWEBVIEW2_WEB_ERROR_STATUS::default();
                if a.WebErrorStatus(&mut error).is_err()
                    || error != COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED
                {
                    w.emit(
                        if committed {
                            SP_LOAD_FAILED
                        } else {
                            SP_PROVISIONAL_FAILED
                        },
                        "Navigation failed",
                        "",
                    );
                }
            }
        }),
        &mut h.completed,
    )?;
    web.add_WebMessageReceived(
        &callback!(WebMessageReceivedEventHandler, |w, sender, args| {
            let a = args.ok_or(E_POINTER)?;
            let web = sender.ok_or(E_POINTER)?;
            let source = string(|p| a.Source(p))?;
            if !source.is_empty() && source == string(|p| web.Source(p))? {
                if let Ok(value) = string(|p| a.TryGetWebMessageAsString(p)) {
                    if file_drop::is_message(&value) {
                        file_drop::receive(&w, &web, &a, &value, &source);
                    } else {
                        w.emit(SP_MESSAGE, &value, &source);
                    }
                }
            }
        }),
        &mut h.message,
    )?;
    web.add_NewWindowRequested(
        &wv::NewWindowRequestedEventHandler::create(Box::new(|_, a| {
            a.ok_or(E_POINTER)?.SetHandled(true)
        })),
        &mut h.popup,
    )?;
    assets::filters(web)?;
    let env = env.clone();
    web.add_WebResourceRequested(
        &callback!(WebResourceRequestedEventHandler, |w, _sender, args| {
            assets::serve(&w, &env, args.ok_or(E_POINTER)?)?;
        }),
        &mut h.resource,
    )?;
    Ok(())
}

fn permission_kind(kind: COREWEBVIEW2_PERMISSION_KIND) -> Option<&'static str> {
    match kind {
        COREWEBVIEW2_PERMISSION_KIND_CAMERA => Some("camera"),
        COREWEBVIEW2_PERMISSION_KIND_MICROPHONE => Some("microphone"),
        COREWEBVIEW2_PERMISSION_KIND_GEOLOCATION => Some("geolocation"),
        COREWEBVIEW2_PERMISSION_KIND_NOTIFICATIONS => Some("notifications"),
        COREWEBVIEW2_PERMISSION_KIND_CLIPBOARD_READ => Some("clipboard-read"),
        _ => None,
    }
}

fn permission_state(decision: i32, transient_and_active: bool) -> COREWEBVIEW2_PERMISSION_STATE {
    if decision == 1 && transient_and_active {
        COREWEBVIEW2_PERMISSION_STATE_ALLOW
    } else {
        COREWEBVIEW2_PERMISSION_STATE_DENY
    }
}

#[test]
fn permission_policy_maps_only_supported_kinds_and_fails_closed() {
    assert_eq!(
        permission_kind(COREWEBVIEW2_PERMISSION_KIND_CAMERA),
        Some("camera")
    );
    assert_eq!(
        permission_kind(COREWEBVIEW2_PERMISSION_KIND_MICROPHONE),
        Some("microphone")
    );
    assert_eq!(
        permission_kind(COREWEBVIEW2_PERMISSION_KIND_GEOLOCATION),
        Some("geolocation")
    );
    assert_eq!(
        permission_kind(COREWEBVIEW2_PERMISSION_KIND_NOTIFICATIONS),
        Some("notifications")
    );
    assert_eq!(
        permission_kind(COREWEBVIEW2_PERMISSION_KIND_CLIPBOARD_READ),
        Some("clipboard-read")
    );
    assert_eq!(
        permission_kind(COREWEBVIEW2_PERMISSION_KIND::default()),
        None
    );
    assert_eq!(
        permission_state(1, true),
        COREWEBVIEW2_PERMISSION_STATE_ALLOW
    );
    assert_eq!(
        permission_state(1, false),
        COREWEBVIEW2_PERMISSION_STATE_DENY
    );
    for code in [2, -1, 3, i32::MAX] {
        assert_eq!(
            permission_state(code, true),
            COREWEBVIEW2_PERMISSION_STATE_DENY
        );
    }
}

// window.stop() or a remote HTTP error can leave a usable document. A local
// error page represents a missing app asset and must never signal readiness.
fn usable_document(status: i32, uri: &str) -> bool {
    (200..300).contains(&status)
        || ((400..600).contains(&status)
            && !uri.is_empty()
            && !uri.starts_with("https://sharpite.localhost/"))
}

#[test]
fn distinguishes_app_asset_failures_from_remote_documents() {
    assert!(!usable_document(
        404,
        "https://sharpite.localhost/index.html"
    ));
    assert!(usable_document(
        200,
        "https://sharpite.localhost/index.html"
    ));
    assert!(usable_document(404, "https://example.com/"));
    assert!(!usable_document(302, "https://example.com/"));
}
