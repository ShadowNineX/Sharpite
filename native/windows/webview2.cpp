#include "sharpite.hpp"
#include <windows.h>
#include <WebView2.h>
#include <map>
#include <memory>
#include <set>
#include <shlwapi.h>
#include <string>
#include <string_view>
#include <wrl.h>
using Microsoft::WRL::Callback;
using Microsoft::WRL::ComPtr;
extern "C" IMAGE_DOS_HEADER __ImageBase;
static sp_event_fn events;
static sp_asset_fn assets;
struct Window {
  int id;
  bool transparent = false;
  bool borderless = false;
  RECT bounds{};
  HWND hwnd;
  std::wstring url, script;
  ComPtr<ICoreWebView2Controller> controller;
  ComPtr<ICoreWebView2> web;
  bool drops = false;
  UINT64 latestNavigation = 0;
  UINT64 committedNavigation = 0;
  bool errorPage = false;
  std::set<UINT64> deniedNavigations;
  EventRegistrationToken navigating{}, completed{}, message{}, popup{},
      resource{}, processFailed{}, contentLoading{}, historyChanged{},
      zoomChanged{};
};
static std::map<int, std::shared_ptr<Window>> windows;

// WebView2 reports unsuccessful completion for window.stop() and HTTP error
// responses even when the browser has committed a usable document.
static bool hasDocumentResponse(ICoreWebView2NavigationCompletedEventArgs *args,
                                LPCWSTR uri) {
  ComPtr<ICoreWebView2NavigationCompletedEventArgs2> details;
  int status = 0;
  if (FAILED(args->QueryInterface(IID_PPV_ARGS(&details))) ||
      FAILED(details->get_HttpStatusCode(&status)))
    return false;
  if (status >= 200 && status < 300)
    return true;
  // An intercepted local 404 is a missing app asset, not a site's error page.
  return status >= 400 && status < 600 && uri &&
         std::wstring_view(uri).find(L"https://sharpite.localhost/") != 0;
}

static std::wstring wide(const char *s) {
  if (!s)
    return {};
  int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s, -1, nullptr, 0);
  if (!n)
    return {};
  std::wstring v(n, L'\0');
  MultiByteToWideChar(CP_UTF8, 0, s, -1, v.data(), n);
  v.pop_back();
  return v;
}
static std::string utf8(const wchar_t *s) {
  if (!s)
    return {};
  int n = WideCharToMultiByte(CP_UTF8, 0, s, -1, nullptr, 0, nullptr, nullptr);
  if (!n)
    return {};
  std::string v(n, '\0');
  WideCharToMultiByte(CP_UTF8, 0, s, -1, v.data(), n, nullptr, nullptr);
  v.pop_back();
  return v;
}
static int emit(int id, int kind, const std::wstring &value = L"",
                const std::wstring &source = L"") {
  auto v = utf8(value.c_str()), s = utf8(source.c_str());
  return events ? events(id, kind, v.c_str(), s.c_str()) : 0;
}
struct AssetReply {
  ICoreWebView2WebResourceRequestedEventArgs *args;
  ICoreWebView2Environment *env;
  bool replied = false;
};
static void assetReply(void *context, int status, const char *mime,
                       const void *bytes, int length) {
  auto c = static_cast<AssetReply *>(context);
  if (c->replied || length < 0 || (!bytes && length))
    return;
  c->replied = true;
  ComPtr<IStream> stream;
  stream.Attach(SHCreateMemStream(static_cast<const BYTE *>(bytes),
                                  static_cast<UINT>(length)));
  auto headers = L"Content-Type: " + wide(mime) +
                 L"\r\nX-Content-Type-Options: nosniff\r\n";
  if (wide(mime).find(L"text/html") == 0)
    headers += L"Content-Security-Policy: frame-src 'none'; child-src 'none'; "
               L"object-src 'none'; frame-ancestors 'none'\r\n";
  ComPtr<ICoreWebView2WebResourceResponse> response;
  if (SUCCEEDED(c->env->CreateWebResourceResponse(
          stream.Get(), status, status == 200 ? L"OK" : L"Error",
          headers.c_str(), &response)))
    c->args->put_Response(response.Get());
}
extern "C" {
int sp_abi_version() { return SP_ABI_VERSION; }
uintptr_t sp_webview_module() {
  return reinterpret_cast<uintptr_t>(&__ImageBase);
}
int sp_extra(int id, int kind, int a, const char *) {
  auto it = windows.find(id);
  if (it == windows.end())
    return 0;
  auto w = it->second;
  switch (kind) {
  case SP_DROPS: {
    bool enable = a != 0;
    if (enable == w->drops)
      return 1;
    ComPtr<ICoreWebView2Controller4> controller4;
    if (w->controller &&
        (FAILED(w->controller.As(&controller4)) ||
         FAILED(controller4->put_AllowExternalDrop(enable ? FALSE : TRUE))))
      return 0;
    w->drops = enable;
    return 1;
  }
  case SP_DEVTOOLS:
    return a && w->web && SUCCEEDED(w->web->OpenDevToolsWindow());
  case SP_CLEAR_DATA: {
    if (a < 1 || a > 3 || !w->web)
      return 0;
    ComPtr<ICoreWebView2_13> web13;
    ComPtr<ICoreWebView2Profile> profile;
    ComPtr<ICoreWebView2Profile2> profile2;
    if (FAILED(w->web.As(&web13)) || FAILED(web13->get_Profile(&profile)) ||
        FAILED(profile.As(&profile2)))
      return 0;
    auto kinds = static_cast<COREWEBVIEW2_BROWSING_DATA_KINDS>(
        ((a & 1) ? COREWEBVIEW2_BROWSING_DATA_KINDS_DISK_CACHE : 0) |
        ((a & 2) ? COREWEBVIEW2_BROWSING_DATA_KINDS_COOKIES : 0));
    return SUCCEEDED(profile2->ClearBrowsingData(
        kinds, Callback<ICoreWebView2ClearBrowsingDataCompletedHandler>(
                   [](HRESULT) -> HRESULT { return S_OK; })
                   .Get()));
  }
  default:
    return 0;
  }
}
int sp_init(sp_event_fn e, sp_asset_fn a) {
  if (!e || !a || !windows.empty())
    return 0;
  events = e;
  assets = a;
  return 1;
}
void sp_webview_detach(int id) {
  auto it = windows.find(id);
  if (it == windows.end())
    return;
  auto w = it->second;
  windows.erase(it);
  if (w->web) {
    w->web->remove_NavigationStarting(w->navigating);
    w->web->remove_NavigationCompleted(w->completed);
    w->web->remove_ContentLoading(w->contentLoading);
    w->web->remove_WebMessageReceived(w->message);
    w->web->remove_NewWindowRequested(w->popup);
    w->web->remove_WebResourceRequested(w->resource);
    w->web->remove_ProcessFailed(w->processFailed);
    w->web->remove_HistoryChanged(w->historyChanged);
    w->controller->remove_ZoomFactorChanged(w->zoomChanged);
  }
  if (w->controller)
    w->controller->Close();
  w->web.Reset();
  w->controller.Reset();
}
void sp_webview_bounds(int id, int moved, int width, int height) {
  auto it = windows.find(id);
  if (it == windows.end())
    return;
  auto w = it->second;
  w->bounds = {0, 0, width, height};
  if (!w->controller)
    return;
  if (moved)
    w->controller->NotifyParentWindowPositionChanged();
  else
    w->controller->put_Bounds(w->bounds);
}
int sp_webview_attach(int id, uintptr_t parent, const wchar_t *url,
                      const wchar_t *script, int transparent, int borderless,
                      const wchar_t *folder, int width, int height) {
  if (id <= 0 || !parent || !url || !script || !folder || !*folder || windows.count(id))
    return 0;
  auto w = std::make_shared<Window>();
  w->id = id;
  w->transparent = transparent != 0;
  w->borderless = borderless != 0;
  w->hwnd = reinterpret_cast<HWND>(parent);
  w->bounds = {0, 0, width, height};
  w->url = url;
  w->script = script;
  windows[id] = w;
  HRESULT hr = CreateCoreWebView2EnvironmentWithOptions(
      nullptr, folder, nullptr,
      Callback<ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler>(
          [w](HRESULT result, ICoreWebView2Environment *env) -> HRESULT {
            if (!windows.count(w->id) || windows[w->id].get() != w.get())
              return S_OK;
            if (FAILED(result) || !env) {
              emit(w->id, SP_ERROR, L"WebView2 environment failed");
              return S_OK;
            }
            ComPtr<ICoreWebView2Environment> keep = env;
            HRESULT controllerResult = env->CreateCoreWebView2Controller(
                w->hwnd,
                Callback<
                    ICoreWebView2CreateCoreWebView2ControllerCompletedHandler>(
                    [w, keep](HRESULT result,
                              ICoreWebView2Controller *controller) -> HRESULT {
                      if (!windows.count(w->id) ||
                          windows[w->id].get() != w.get()) {
                        if (controller) controller->Close();
                        return S_OK;
                      }
                      if (FAILED(result) || !controller) {
                        emit(w->id, SP_ERROR, L"WebView2 controller failed");
                        return S_OK;
                      }
                      w->controller = controller;
                      if (w->drops) {
                        ComPtr<ICoreWebView2Controller4> controller4;
                        if (FAILED(w->controller.As(&controller4)) ||
                            FAILED(controller4->put_AllowExternalDrop(FALSE))) {
                          w->drops = false;
                          emit(w->id, SP_ERROR,
                               L"WebView2 file drop support unavailable");
                          return S_OK;
                        }
                      }
                      if (FAILED(controller->get_CoreWebView2(&w->web)) || !w->web) {
                        controller->Close();
                        w->controller.Reset();
                        emit(w->id, SP_ERROR, L"WebView2 initialization failed");
                        return S_OK;
                      }
                      if (w->transparent) {
                        ComPtr<ICoreWebView2Controller2> controller2;
                        COREWEBVIEW2_COLOR clear = {0, 0, 0, 0};
                        if (FAILED(controller->QueryInterface(IID_PPV_ARGS(&controller2))) ||
                            FAILED(controller2->put_DefaultBackgroundColor(clear))) {
                          emit(w->id, SP_ERROR, L"WebView2 transparent background unavailable");
                          return S_OK;
                        }
                      }
                      if (w->borderless && (w->url.find(L"https://sharpite.localhost/") == 0 ||
                                            w->url.find(L"http://127.0.0.1:") == 0)) {
                        ComPtr<ICoreWebView2Settings> settings;
                        ComPtr<ICoreWebView2Settings9> regions;
                        if (SUCCEEDED(w->web->get_Settings(&settings)) && settings &&
                            SUCCEEDED(settings.As(&regions)))
                          regions->put_IsNonClientRegionSupportEnabled(TRUE);
                      }
                      controller->put_Bounds(w->bounds);
                      w->web->add_HistoryChanged(
                          Callback<ICoreWebView2HistoryChangedEventHandler>(
                              [id = w->id](ICoreWebView2 *,
                                           IUnknown *) -> HRESULT {
                                emit(id, SP_WINDOW_CHANGED);
                                return S_OK;
                              })
                              .Get(),
                          &w->historyChanged);
                      controller->add_ZoomFactorChanged(
                          Callback<ICoreWebView2ZoomFactorChangedEventHandler>(
                              [id = w->id](ICoreWebView2Controller *,
                                           IUnknown *) -> HRESULT {
                                emit(id, SP_WINDOW_CHANGED);
                                return S_OK;
                              })
                              .Get(),
                          &w->zoomChanged);

                      w->web->add_ProcessFailed(
                          Callback<ICoreWebView2ProcessFailedEventHandler>(
                              [w](ICoreWebView2 *, ICoreWebView2ProcessFailedEventArgs *args) -> HRESULT {
                                COREWEBVIEW2_PROCESS_FAILED_KIND kind;
                                if (windows.count(w->id) && windows[w->id].get() == w.get() &&
                                    SUCCEEDED(args->get_ProcessFailedKind(&kind)) &&
                                    (kind == COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED ||
                                     kind == COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED))
                                  emit(w->id, SP_PROCESS_LOST,
                                       L"WebView2 process exited");
                                return S_OK;
                              }).Get(), &w->processFailed);
                      w->web->add_NavigationStarting(
                          Callback<ICoreWebView2NavigationStartingEventHandler>(
                              [w](ICoreWebView2 *,
                                  ICoreWebView2NavigationStartingEventArgs *a)
                                  -> HRESULT {
                                LPWSTR u = nullptr;
                                a->get_Uri(&u);
                                int cancel =
                                    emit(w->id, SP_NAVIGATING, u ? u : L"");
                                CoTaskMemFree(u);
                                UINT64 navigationId = 0;
                                a->get_NavigationId(&navigationId);
                                if (cancel) {
                                  w->deniedNavigations.insert(navigationId);
                                  a->put_Cancel(TRUE);
                                } else {
                                  w->latestNavigation = navigationId;
                                }
                                return S_OK;
                              })
                              .Get(),
                          &w->navigating);
                      w->web->add_ContentLoading(
                          Callback<ICoreWebView2ContentLoadingEventHandler>(
                              [w](ICoreWebView2 *web, ICoreWebView2ContentLoadingEventArgs *a) -> HRESULT {
                                UINT64 navigationId = 0; BOOL errorPage = FALSE;
                                a->get_NavigationId(&navigationId);
                                a->get_IsErrorPage(&errorPage);
                                if (navigationId == w->latestNavigation &&
                                    !w->deniedNavigations.count(navigationId)) {
                                  w->committedNavigation = navigationId;
                                  w->errorPage = errorPage != FALSE;
                                  LPWSTR uri = nullptr;
                                  web->get_Source(&uri);
                                  emit(w->id, SP_COMMITTED, !errorPage && uri ? uri : L"");
                                  CoTaskMemFree(uri);
                                }
                                return S_OK;
                              }).Get(), &w->contentLoading);
                      w->web->add_NavigationCompleted(
                          Callback<
                              ICoreWebView2NavigationCompletedEventHandler>(
                              [w](ICoreWebView2 *web,
                                  ICoreWebView2NavigationCompletedEventArgs *a)
                                  -> HRESULT {
                                UINT64 navigationId = 0;
                                a->get_NavigationId(&navigationId);
                                if (w->deniedNavigations.erase(navigationId) || navigationId != w->latestNavigation)
                                  return S_OK;
                                BOOL ok = FALSE;
                                a->get_IsSuccess(&ok);
                                LPWSTR u = nullptr;
                                web->get_Source(&u);
                                bool committed = navigationId == w->committedNavigation;
                                if (ok || (committed && !w->errorPage && hasDocumentResponse(a, u)))
                                  emit(w->id, SP_READY, u ? u : L"");
                                else {
                                  COREWEBVIEW2_WEB_ERROR_STATUS status;
                                  if (FAILED(a->get_WebErrorStatus(&status)) ||
                                      status != COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED)
                                    emit(w->id, committed ? SP_LOAD_FAILED : SP_PROVISIONAL_FAILED,
                                         L"Navigation failed");
                                }
                                CoTaskMemFree(u);
                                return S_OK;
                              })
                              .Get(),
                          &w->completed);
                      w->web->add_WebMessageReceived(
                          Callback<ICoreWebView2WebMessageReceivedEventHandler>(
                              [w](ICoreWebView2 *web,
                                  ICoreWebView2WebMessageReceivedEventArgs *a)
                                  -> HRESULT {
                                LPWSTR source = nullptr;
                                LPWSTR current = nullptr;
                                LPWSTR message = nullptr;
                                a->get_Source(&source);
                                web->get_Source(&current);
                                if (source && current &&
                                    wcscmp(source, current) == 0 &&
                                    SUCCEEDED(
                                        a->TryGetWebMessageAsString(&message)))
                                  emit(w->id, SP_MESSAGE, message, source);
                                CoTaskMemFree(message);
                                CoTaskMemFree(source);
                                CoTaskMemFree(current);
                                return S_OK;
                              })
                              .Get(),
                          &w->message);
                      w->web->add_NewWindowRequested(
                          Callback<ICoreWebView2NewWindowRequestedEventHandler>(
                              [](ICoreWebView2 *,
                                 ICoreWebView2NewWindowRequestedEventArgs *a)
                                  -> HRESULT {
                                a->put_Handled(TRUE);
                                return S_OK;
                              })
                              .Get(),
                          &w->popup);
                      w->web->AddWebResourceRequestedFilter(
                          L"https://sharpite.localhost/*",
                          COREWEBVIEW2_WEB_RESOURCE_CONTEXT_ALL);
                      w->web->add_WebResourceRequested(
                          Callback<
                              ICoreWebView2WebResourceRequestedEventHandler>(
                              [w, keep](
                                  ICoreWebView2 *,
                                  ICoreWebView2WebResourceRequestedEventArgs *a)
                                  -> HRESULT {
                                ComPtr<ICoreWebView2WebResourceRequest> request;
                                a->get_Request(&request);
                                LPWSTR uri = nullptr;
                                request->get_Uri(&uri);
                                auto u = utf8(uri);
                                CoTaskMemFree(uri);
                                AssetReply response{a, keep.Get()};
                                assets(w->id, u.c_str(), &response, assetReply);
                                if (!response.replied)
                                  assetReply(&response, 404, "text/plain",
                                             nullptr, 0);
                                return S_OK;
                              })
                              .Get(),
                          &w->resource);
                      if (!w->script.empty()) {
                        HRESULT scriptResult =
                            w->web->AddScriptToExecuteOnDocumentCreated(
                                w->script.c_str(),
                                Callback<
                                    ICoreWebView2AddScriptToExecuteOnDocumentCreatedCompletedHandler>(
                                    [w](HRESULT result, LPCWSTR) -> HRESULT {
                                      if (!windows.count(w->id) ||
                                          windows[w->id].get() != w.get())
                                        return S_OK;
                                      if (FAILED(result))
                                        emit(w->id, SP_ERROR,
                                             L"WebView2 script registration "
                                             L"failed");
                                      else
                                        w->web->Navigate(w->url.c_str());
                                      return S_OK;
                                    })
                                    .Get());
                        if (FAILED(scriptResult))
                          emit(w->id, SP_ERROR,
                               L"WebView2 script registration failed");
                      } else
                        w->web->Navigate(w->url.c_str());
                      return S_OK;
                    })
                    .Get());
            if (FAILED(controllerResult))
              emit(w->id, SP_ERROR, L"WebView2 controller creation failed");
            return S_OK;
          })
          .Get());
  if (FAILED(hr)) {
    windows.erase(id);
    return 0;
  }
  return 1;
}
int sp_inspect(int id, sp_window_info *out) {
  auto it = windows.find(id);
  if (it == windows.end() || !out)
    return 0;
  auto w = it->second;
  *out = {};
  double zoom = 1;
  if (w->controller)
    w->controller->get_ZoomFactor(&zoom);
  out->zoom = static_cast<int>(zoom * 100 + 0.5);
  BOOL b = FALSE;
  if (w->web) {
    w->web->get_CanGoBack(&b);
    out->can_back = b;
    b = FALSE;
    w->web->get_CanGoForward(&b);
    out->can_forward = b;
  }
  return 1;
}
int sp_control(int id, int cmd, int a, int, const char *) {
  auto it = windows.find(id);
  if (it == windows.end())
    return 0;
  auto w = it->second;
  switch (cmd) {
  case SP_ZOOM:
    return w->controller && SUCCEEDED(w->controller->put_ZoomFactor(a / 100.0));
  case SP_BACK:
    return w->web && SUCCEEDED(w->web->GoBack());
  case SP_FORWARD:
    return w->web && SUCCEEDED(w->web->GoForward());
  case SP_PRINT: {
    ComPtr<ICoreWebView2_16> web16;
    return w->web && SUCCEEDED(w->web.As(&web16)) &&
           SUCCEEDED(
               web16->ShowPrintUI(COREWEBVIEW2_PRINT_DIALOG_KIND_BROWSER));
  }
  default:
    return 0;
  }
}
void sp_send(int id, const char *m) {
  auto it = windows.find(id);
  if (it != windows.end() && it->second->web)
    it->second->web->PostWebMessageAsString(wide(m).c_str());
}
void sp_reload(int id) {
  auto i = windows.find(id);
  if (i != windows.end() && i->second->web)
    i->second->web->Reload();
}
}
