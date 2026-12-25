#include "sharpite.hpp"
#include <windows.h>
#include <WebView2.h>
#include <WebView2EnvironmentOptions.h>
#include <algorithm>
#include <cwchar>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <shlwapi.h>
#include <string>
#include <string_view>
#include <vector>
#include <wrl.h>
using Microsoft::WRL::Callback;
using Microsoft::WRL::ComPtr;
using Microsoft::WRL::FtmBase;
using Microsoft::WRL::Make;
using Microsoft::WRL::RuntimeClass;
using Microsoft::WRL::RuntimeClassFlags;
using Microsoft::WRL::ClassicCom;
extern "C" IMAGE_DOS_HEADER __ImageBase;
static sp_event_fn events;
static sp_asset_fn assets;
static sp_upload_fn uploads;
static sp_asset_request_fn asset_request;
static bool asset_middleware;
static std::vector<std::string> resource_origins;
static int next_asset_ticket;
struct AssetDeferral {
  ComPtr<ICoreWebView2WebResourceRequestedEventArgs> args;
  ComPtr<ICoreWebView2Environment> env;
  ComPtr<ICoreWebView2Deferral> deferral;
  ~AssetDeferral() { if (deferral) deferral->Complete(); }
};
struct Window {
  int id;
  bool transparent = false;
  bool borderless = false;
  RECT bounds{};
  HWND hwnd;
  std::wstring url, script;
  ComPtr<ICoreWebView2Controller> controller;
  ComPtr<ICoreWebView2> web;
  std::map<int, std::unique_ptr<AssetDeferral>> asset_requests;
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
  bool binary;
  bool replied = false;
};
class AssetStream final : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IStream, FtmBase> {
 public:
  explicit AssetStream(std::shared_ptr<const sp_asset_stream> body, int64_t position = 0)
      : body_(std::move(body)), position_(position) {}

  HRESULT STDMETHODCALLTYPE Read(void *bytes, ULONG length, ULONG *count) override {
    std::lock_guard lock(gate_);
    if (count) *count = 0;
    if (!bytes && length) return STG_E_INVALIDPOINTER;
    ULONG total = 0;
    while (total < length && position_ < body_->length) {
      const auto requested = (std::min)(length - total, 65536UL);
      int n = body_->read(body_->ctx, position_, static_cast<BYTE *>(bytes) + total, requested);
      if (n <= 0 || static_cast<ULONG>(n) > requested) return STG_E_READFAULT;
      position_ += n;
      total += n;
    }
    if (count) *count = total;
    return total == length ? S_OK : S_FALSE;
  }

  HRESULT STDMETHODCALLTYPE Seek(LARGE_INTEGER delta, DWORD origin, ULARGE_INTEGER *position) override {
    std::lock_guard lock(gate_);
    if (origin > STREAM_SEEK_END) return STG_E_INVALIDFUNCTION;
    int64_t base = origin == STREAM_SEEK_SET ? 0 : origin == STREAM_SEEK_CUR ? position_ : body_->length;
    if (delta.QuadPart < -base || delta.QuadPart > INT64_MAX - base) return STG_E_INVALIDFUNCTION;
    position_ = base + delta.QuadPart;
    if (position) position->QuadPart = position_;
    return S_OK;
  }

  HRESULT STDMETHODCALLTYPE Stat(STATSTG *info, DWORD) override {
    if (!info) return STG_E_INVALIDPOINTER;
    *info = {};
    info->type = STGTY_STREAM;
    info->cbSize.QuadPart = body_->length;
    info->grfMode = STGM_READ;
    return S_OK;
  }

  HRESULT STDMETHODCALLTYPE Clone(IStream **stream) override {
    if (!stream) return STG_E_INVALIDPOINTER;
    std::lock_guard lock(gate_);
    *stream = Make<AssetStream>(body_, position_).Detach();
    return *stream ? S_OK : E_OUTOFMEMORY;
  }

  HRESULT STDMETHODCALLTYPE Write(const void *, ULONG, ULONG *) override { return STG_E_ACCESSDENIED; }
  HRESULT STDMETHODCALLTYPE SetSize(ULARGE_INTEGER) override { return STG_E_ACCESSDENIED; }
  HRESULT STDMETHODCALLTYPE CopyTo(IStream *, ULARGE_INTEGER, ULARGE_INTEGER *, ULARGE_INTEGER *) override { return E_NOTIMPL; }
  HRESULT STDMETHODCALLTYPE Commit(DWORD) override { return E_NOTIMPL; }
  HRESULT STDMETHODCALLTYPE Revert() override { return E_NOTIMPL; }
  HRESULT STDMETHODCALLTYPE LockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }
  HRESULT STDMETHODCALLTYPE UnlockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }

 private:
  std::shared_ptr<const sp_asset_stream> body_;
  std::mutex gate_;
  int64_t position_;
};
static void assetReply(void *context, int status, const char *mime,
                       const char *extra, const void *bytes, int length, const sp_asset_stream *body) {
  auto c = static_cast<AssetReply *>(context);
  if (c->replied || length < 0 || (!bytes && length)) {
    if (body) body->close(body->ctx);
    return;
  }
  c->replied = true;
  ComPtr<IStream> stream;
  if (body) {
    auto owned = std::shared_ptr<const sp_asset_stream>(new sp_asset_stream(*body),
        [](const sp_asset_stream *value) { value->close(value->ctx); delete value; });
    stream = Make<AssetStream>(std::move(owned));
  } else
    stream.Attach(SHCreateMemStream(static_cast<const BYTE *>(bytes), static_cast<UINT>(length)));
  auto headers = L"Content-Type: " + wide(mime) +
                 L"\r\nX-Content-Type-Options: nosniff\r\n";
  if (extra) headers += wide(extra);
  else if (c->binary) headers += L"Cache-Control: no-store\r\n";
  if (!extra && wide(mime).find(L"text/html") == 0)
    headers += L"Content-Security-Policy: frame-src 'none'; child-src 'none'; "
               L"object-src 'none'; frame-ancestors 'none'\r\n";
  ComPtr<ICoreWebView2WebResourceResponse> response;
  if (SUCCEEDED(c->env->CreateWebResourceResponse(
          stream.Get(), status, status == 200 ? L"OK" : status == 206 ? L"Partial Content" : status == 204 ? L"No Content" : L"Error",
          headers.c_str(), &response)))
    c->args->put_Response(response.Get());
}
static std::string requestHeader(ICoreWebView2HttpRequestHeaders *headers,
                                 const wchar_t *name) {
  LPWSTR value = nullptr;
  if (headers) headers->GetHeader(name, &value);
  auto result = utf8(value);
  CoTaskMemFree(value);
  return result;
}
static bool collectHeaders(ICoreWebView2WebResourceRequest *request, std::string &text) {
  ComPtr<ICoreWebView2HttpRequestHeaders> headers;
  ComPtr<ICoreWebView2HttpHeadersCollectionIterator> iterator;
  if (FAILED(request->get_Headers(&headers)) || FAILED(headers->GetIterator(&iterator))) return false;
  BOOL available = FALSE;
  if (FAILED(iterator->get_HasCurrentHeader(&available))) return false;
  while (available) {
    LPWSTR name = nullptr, value = nullptr;
    auto result = iterator->GetCurrentHeader(&name, &value);
    auto key = utf8(name), data = utf8(value);
    CoTaskMemFree(name);
    CoTaskMemFree(value);
    if (FAILED(result) || key.size() + data.size() + text.size() + 2 > SP_ASSET_HEADER_LIMIT)
      return false;
    text += key + ':' + data + '\n';
    if (FAILED(iterator->MoveNext(&available))) return false;
  }
  return true;
}
static bool collectBody(ICoreWebView2WebResourceRequest *request, std::vector<BYTE> &body) {
  ComPtr<IStream> stream;
  if (FAILED(request->get_Content(&stream))) return false;
  if (!stream) return true;
  BYTE chunk[16384];
  for (;;) {
    ULONG count = 0;
    if (FAILED(stream->Read(chunk, sizeof(chunk), &count)) || count > sizeof(chunk) ||
        body.size() + count > SP_ASSET_REQUEST_BODY_LIMIT) return false;
    if (!count) return true;
    body.insert(body.end(), chunk, chunk + count);
  }
}
static int readUpload(void *context, void *bytes, int length) {
  auto request = static_cast<ICoreWebView2WebResourceRequest *>(context);
  ComPtr<IStream> stream;
  if (FAILED(request->get_Content(&stream))) return 0;
  if (!stream) return length == 0;
  auto buffer = static_cast<unsigned char *>(bytes);
  while (length > 0) {
    ULONG count = 0;
    if (FAILED(stream->Read(buffer, static_cast<ULONG>(length), &count)) ||
        count == 0 || count > static_cast<ULONG>(length))
      return 0;
    buffer += count;
    length -= count;
  }
  unsigned char extra;
  ULONG count = 0;
  return SUCCEEDED(stream->Read(&extra, 1, &count)) && count == 0;
}
extern "C" {
int sp_abi_version() { return SP_ABI_VERSION; }
int sp_supports_upload() { return 1; }
void sp_asset_middleware(sp_asset_request_fn request, sp_asset_cancel_fn, int middleware, const char *names) {
  asset_request = request;
  asset_middleware = middleware != 0;
  resource_origins.clear();
  std::string_view remaining(names);
  while (!remaining.empty()) {
    auto separator = remaining.find('\n');
    resource_origins.push_back("https://" + std::string(remaining.substr(0, separator)) + ".sharpite-resource.localhost/");
    if (separator == std::string_view::npos) break;
    remaining.remove_prefix(separator + 1);
  }
}
void sp_asset_complete(int id, int ticket, int status, const char *mime,
                       const char *headers, const void *body, int length, const sp_asset_stream *stream) {
  auto window = windows.find(id);
  if (window == windows.end()) {
    if (stream) stream->close(stream->ctx);
    return;
  }
  auto entry = window->second->asset_requests.extract(ticket);
  if (entry.empty()) {
    if (stream) stream->close(stream->ctx);
    return;
  }
  auto pending = std::move(entry.mapped());
  AssetReply reply{pending->args.Get(), pending->env.Get(), false};
  assetReply(&reply, status, mime, headers, body, length, stream);
}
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
int sp_init(sp_event_fn e, sp_asset_fn a, sp_upload_fn upload) {
  if (!e || !a || !upload || !windows.empty())
    return 0;
  events = e;
  assets = a;
  uploads = upload;
  return 1;
}
void sp_webview_detach(int id) {
  auto it = windows.find(id);
  if (it == windows.end())
    return;
  auto w = it->second;
  windows.erase(it);
  w->asset_requests.clear();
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

// wingdi.h also defines SP_ERROR. Report failures through Sharpite's event code.
#undef SP_ERROR

static void emitWebViewInitializationError(int id, bool fixedRuntime,
                                           const wchar_t *failure, HRESULT result) {
  if (!fixedRuntime) {
    emit(id, SP_ERROR, failure);
    return;
  }
  wchar_t code[11]{};
  swprintf_s(code, L"0x%08lX", static_cast<unsigned long>(result));
  std::wstring message = failure;
  message += L" for the Fixed Version runtime (";
  message += code;
  message += L"). Check the runtime files, architecture and permissions, "
             L"and the writable WebView2 profile.";
  emit(id, SP_ERROR, message);
}

static int attachWebView(int id, uintptr_t parent, const wchar_t *url,
                         const wchar_t *script, int transparent, int borderless,
                         const wchar_t *folder, int width, int height,
                         const wchar_t *runtime, bool singleSignOn = false) {
  if (id <= 0 || !parent || !url || !script || !folder || !*folder || windows.count(id))
    return 0;
  ComPtr<CoreWebView2EnvironmentOptions> options;
  if (singleSignOn) {
    options = Make<CoreWebView2EnvironmentOptions>();
    if (!options || FAILED(options->put_AllowSingleSignOnUsingOSPrimaryAccount(TRUE)))
      return 0;
  }
  auto w = std::make_shared<Window>();
  w->id = id;
  w->transparent = transparent != 0;
  w->borderless = borderless != 0;
  w->hwnd = reinterpret_cast<HWND>(parent);
  w->bounds = {0, 0, width, height};
  w->url = url;
  w->script = script;
  windows[id] = w;
  const bool fixedRuntime = runtime != nullptr;
  HRESULT hr = CreateCoreWebView2EnvironmentWithOptions(
      runtime, folder, options.Get(),
      Callback<ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler>(
          [w, fixedRuntime](HRESULT result, ICoreWebView2Environment *env) -> HRESULT {
            if (!windows.count(w->id) || windows[w->id].get() != w.get())
              return S_OK;
            if (FAILED(result) || !env) {
              emitWebViewInitializationError(w->id, fixedRuntime,
                  L"WebView2 environment failed", FAILED(result) ? result : E_UNEXPECTED);
              return S_OK;
            }
            ComPtr<ICoreWebView2Environment> keep = env;
            HRESULT controllerResult = env->CreateCoreWebView2Controller(
                w->hwnd,
                Callback<
                    ICoreWebView2CreateCoreWebView2ControllerCompletedHandler>(
                    [w, keep, fixedRuntime](HRESULT result,
                              ICoreWebView2Controller *controller) -> HRESULT {
                      if (!windows.count(w->id) ||
                          windows[w->id].get() != w.get()) {
                        if (controller) controller->Close();
                        return S_OK;
                      }
                      if (FAILED(result) || !controller) {
                        emitWebViewInitializationError(w->id, fixedRuntime,
                            L"WebView2 controller failed", FAILED(result) ? result : E_UNEXPECTED);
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
                      w->web->AddWebResourceRequestedFilter(
                          L"https://sharpite-assets.localhost/*",
                          COREWEBVIEW2_WEB_RESOURCE_CONTEXT_ALL);
                      for (const auto &origin : resource_origins) {
                        auto filter = wide(origin.c_str()) + L"*";
                        HRESULT added = w->web->AddWebResourceRequestedFilter(
                            filter.c_str(), COREWEBVIEW2_WEB_RESOURCE_CONTEXT_ALL);
                        if (FAILED(added)) {
                          emit(w->id, SP_ERROR, L"Could not register a webview resource origin");
                          return S_OK;
                        }
                      }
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
                                const bool download = u.rfind("https://sharpite.localhost/_sharpite/binary/", 0) == 0;
                                const bool upload = u.rfind("https://sharpite.localhost/_sharpite/upload/", 0) == 0;
                                const bool file = u.rfind("https://sharpite-assets.localhost/", 0) == 0;
                                AssetReply response{a, keep.Get(), download || upload};
                                if (file) {
                                  LPWSTR method = nullptr;
                                  request->get_Method(&method);
                                  auto verb = utf8(method);
                                  CoTaskMemFree(method);
                                  ComPtr<ICoreWebView2HttpRequestHeaders> headers;
                                  request->get_Headers(&headers);
                                  auto range = requestHeader(headers.Get(), L"Range");
                                  auto origin = requestHeader(headers.Get(), L"Origin");
                                  assets(w->id, u.c_str(), verb.c_str(), range.c_str(), origin.c_str(), &response, assetReply);
                                  if (!response.replied) assetReply(&response, 404, "text/plain", nullptr, nullptr, 0, nullptr);
                                  return S_OK;
                                }
                                if (download || upload) {
                                  LPWSTR method = nullptr;
                                  request->get_Method(&method);
                                  const bool allowed = method && std::wstring_view(method) == (upload ? L"POST" : L"GET");
                                  CoTaskMemFree(method);
                                  if (upload || !allowed) {
                                    const bool accepted = upload && allowed &&
                                        uploads(w->id, u.c_str(), request.Get(), readUpload);
                                    assetReply(&response, accepted ? 200 : 404, "text/plain", nullptr, nullptr, 0, nullptr);
                                    return S_OK;
                                  }
                                }
                                bool custom = std::any_of(resource_origins.begin(), resource_origins.end(),
                                    [&u](const std::string &origin) { return u.rfind(origin, 0) == 0; });
                                if (asset_request && (custom || asset_middleware) && !download && !upload) {
                                  std::string headers;
                                  std::vector<BYTE> body;
                                  if (!collectHeaders(request.Get(), headers) || !collectBody(request.Get(), body)) {
                                    assetReply(&response, 413, "text/plain", "Content-Length: 0\r\n", nullptr, 0, nullptr);
                                    return S_OK;
                                  }
                                  auto pending = std::make_unique<AssetDeferral>();
                                  pending->args = a;
                                  pending->env = keep;
                                  if (FAILED(a->GetDeferral(&pending->deferral))) return E_FAIL;
                                  LPWSTR method = nullptr;
                                  request->get_Method(&method);
                                  auto verb = utf8(method);
                                  CoTaskMemFree(method);
                                  const int ticket = ++next_asset_ticket;
                                  w->asset_requests.emplace(ticket, std::move(pending));
                                  asset_request(w->id, ticket, u.c_str(), verb.c_str(), headers.c_str(),
                                                body.data(), static_cast<int>(body.size()));
                                  return S_OK;
                                }
                                assets(w->id, u.c_str(), nullptr, nullptr, nullptr, &response, assetReply);
                                if (!response.replied)
                                  assetReply(&response, 404, "text/plain",
                                             nullptr, nullptr, 0, nullptr);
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
              emitWebViewInitializationError(w->id, fixedRuntime,
                  L"WebView2 controller creation failed", controllerResult);
            return S_OK;
          })
          .Get());
  if (FAILED(hr)) {
    windows.erase(id);
    if (fixedRuntime)
      emitWebViewInitializationError(id, true, L"WebView2 environment creation failed", hr);
    return 0;
  }
  return 1;
}

int sp_webview_attach(int id, uintptr_t parent, const wchar_t *url,
                      const wchar_t *script, int transparent, int borderless,
                      const wchar_t *folder, int width, int height) {
  return attachWebView(id, parent, url, script, transparent, borderless, folder,
                       width, height, nullptr);
}

extern "C" SP int sp_webview_attach_with_runtime(
    int id, uintptr_t parent, const wchar_t *url, const wchar_t *script,
    int transparent, int borderless, const wchar_t *folder, int width, int height,
    const wchar_t *runtime) {
  if (!runtime || !*runtime)
    return 0;
  return attachWebView(id, parent, url, script, transparent, borderless, folder,
                       width, height, runtime);
}

extern "C" SP int sp_webview_attach_with_sso(
    int id, uintptr_t parent, const wchar_t *url, const wchar_t *script,
    int transparent, int borderless, const wchar_t *folder, int width, int height,
    const wchar_t *runtime) {
  if (runtime && !*runtime)
    return 0;
  return attachWebView(id, parent, url, script, transparent, borderless, folder,
                       width, height, runtime, true);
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
