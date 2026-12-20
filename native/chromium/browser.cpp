#include "renderer.hpp"
#include "wayland.hpp"
#include "assets.hpp"
#include "include/cef_browser.h"
#include "include/cef_client.h"
#include "include/cef_parser.h"
#include "include/cef_permission_handler.h"
#include "include/cef_task.h"

#include <charconv>
#include <cmath>
#include <optional>
#include <semaphore>
#include <thread>
#if defined(OS_LINUX)
#include <X11/Xlib.h>
#include <signal.h>
#endif

namespace {
std::map<int, CefRefPtr<CefBrowser>> browsers;
std::map<int, CefRefPtr<wayland::Surface>> surfaces;
std::map<std::string, CefRefPtr<CefRequestContext>> profiles;
std::map<std::string, CefRefPtr<CefRequestContext>> development_profiles;
std::string cache_root;
bool stopping = false;
std::map<int, std::vector<wire::Frame>> opening;
void Execute(const wire::Frame& frame);

using renderer::Origin;
class Inspector final : public CefClient {
  IMPLEMENT_REFCOUNTING(Inspector);
};

class CacheClearCompletion final : public CefCompletionCallback {
 public:
  void OnComplete() override {}

 private:
  IMPLEMENT_REFCOUNTING(CacheClearCompletion);
};

constexpr char local_origin[] = "https://sharpite.localhost/";
constexpr char resource_host_suffix[] = ".sharpite-resource.localhost";

#if defined(OS_WIN)
std::set<int> closing;

// The browser HWND belongs to CEF's UI thread, not the managed parent.
// Tear it down on that thread after DoClose returns.
class DetachWindow final : public CefTask {
 public:
  explicit DetachWindow(CefRefPtr<CefBrowser> browser) : browser_(browser) {}
  void Execute() override {
    if (browser_->IsValid()) DestroyWindow(browser_->GetHost()->GetWindowHandle());
  }
 private:
  const CefRefPtr<CefBrowser> browser_;
  IMPLEMENT_REFCOUNTING(DetachWindow);
};
#endif

std::string WithoutFragment(const CefString& url) {
  auto value = url.ToString();
  return value.substr(0, value.find('#'));
}

class Client final : public CefClient, public CefLifeSpanHandler, public CefLoadHandler,
                     public CefRequestHandler, public CefResourceRequestHandler, public CefPermissionHandler {
 public:
  Client(int id, CefRefPtr<CefDictionaryValue> options, uintptr_t parent, CefRefPtr<wayland::Surface> surface)
    : id_(id), parent_(parent), surface_(surface), remote_(options->GetBool("remote")),
      middleware_(options->GetBool("assetMiddleware")), origin_(Origin(options->GetString("url"))),
      allowed_(renderer::Origins(options)), resources_(renderer::Origins(options, "resourceOrigins")),
      entry_(WithoutFragment(options->GetString("url"))),
      vite_middleware_(options->GetBool("viteAssetMiddleware") && middleware_ && !remote_ &&
                       origin_ == local_origin && allowed_.contains(local_origin)) {}

  CefRefPtr<CefRenderHandler> GetRenderHandler() override { return surface_.get(); }
  CefRefPtr<CefDisplayHandler> GetDisplayHandler() override { return surface_.get(); }
  CefRefPtr<CefLifeSpanHandler> GetLifeSpanHandler() override { return this; }
  CefRefPtr<CefLoadHandler> GetLoadHandler() override { return this; }
  CefRefPtr<CefRequestHandler> GetRequestHandler() override { return this; }
  CefRefPtr<CefPermissionHandler> GetPermissionHandler() override { return vite_middleware_ ? this : nullptr; }

  bool OnShowPermissionPrompt(CefRefPtr<CefBrowser>, uint64_t, const CefString& requesting_origin,
                              uint32_t permissions, CefRefPtr<CefPermissionPromptCallback> callback) override {
    // Vite HMR opens a socket to its loopback listener from the synthetic app origin.
    // Keep this grant in the transient development context and require the app origin.
    if (!vite_middleware_ || permissions != CEF_PERMISSION_TYPE_LOOPBACK_NETWORK ||
        Origin(requesting_origin) != local_origin) return false;
    callback->Continue(CEF_PERMISSION_RESULT_ACCEPT);
    return true;
  }

  bool Allowed(const CefString& url) const {
    CefURLParts parts;
    if (assets::IsUpload(url.ToString()) || !CefParseURL(url, parts) ||
        Origin(url) == assets::file_origin) return false;
    if (!remote_) {
      // Local viewers have no bridge origins. Only the initial HTML document
      // and its hash routes may navigate, including on the Vite dev server.
      if (origin_.empty() || CefString(&parts.origin) != origin_) return false;
      return !allowed_.empty() || WithoutFragment(url) == entry_;
    }
    return CefString(&parts.scheme) == "https" && !CefString(&parts.host).empty() &&
           CefString(&parts.host) != "sharpite.localhost" &&
           !CefString(&parts.host).ToString().ends_with(resource_host_suffix);
  }

  bool OnBeforeBrowse(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame,
                      CefRefPtr<CefRequest> request, bool, bool) override {
    return !frame->IsMain() || !Allowed(request->GetURL());
  }

  bool OnBeforePopup(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, int, const CefString&,
                     const CefString&, CefLifeSpanHandler::WindowOpenDisposition, bool, const CefPopupFeatures&,
                     CefWindowInfo&, CefRefPtr<CefClient>&, CefBrowserSettings&,
                     CefRefPtr<CefDictionaryValue>&, bool*) override { return true; }

  CefRefPtr<CefResourceRequestHandler> GetResourceRequestHandler(
      CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest> request,
      bool navigation, bool download, const CefString&, bool& disable_default) override {
    auto origin = Origin(request->GetURL());
    if ((navigation || download) && (assets::IsUpload(request->GetURL().ToString()) || origin == assets::file_origin)) {
      disable_default = true;
      return nullptr;
    }
    // Intercept the reserved host before DNS. Reject redirected top-level
    // navigations that would escape a local app's origin as well.
    if (download || (navigation && !Allowed(request->GetURL())) ||
        origin == local_origin || origin == assets::file_origin || resources_.contains(origin)) {
      disable_default = true;
      return this;
    }
    return nullptr;
  }

  CefRefPtr<CefResourceHandler> GetResourceHandler(CefRefPtr<CefBrowser>,
      CefRefPtr<CefFrame>, CefRefPtr<CefRequest> request) override {
    const auto url = request->GetURL().ToString();
    const auto origin = Origin(url);
    if (!remote_ && origin == assets::file_origin) return new assets::Resource(id_, true);
    if (!remote_ && !allowed_.empty() && resources_.contains(origin)) return new assets::Resource(id_, false, true);
    if (remote_ || origin_ != local_origin || origin != local_origin) return nullptr;
    if (middleware_ && !assets::IsBinary(url)) return new assets::Resource(id_, false, true);
    if (request->GetMethod() != (assets::IsUpload(url) ? "POST" : "GET")) return nullptr;
    return new assets::Resource(id_);
  }

  void OnLoadStart(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, TransitionType) override {
    if (frame->IsMain()) wire::Emit(wire::Committed, id_, frame->GetURL());
  }
  void OnLoadEnd(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, int) override {
    if (frame->IsMain()) wire::Emit(wire::Ready, id_, frame->GetURL());
  }
  void OnLoadingStateChange(CefRefPtr<CefBrowser>, bool, bool back, bool forward) override {
    wire::Emit(wire::History, id_, {}, {}, (back ? 1 : 0) | (forward ? 2 : 0));
  }
  void OnLoadError(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, ErrorCode code,
                   const CefString& error, const CefString&) override {
    if (frame->IsMain() && code != ERR_ABORTED)
      wire::Emit(wire::Provisional, id_, error);
  }
  void OnRenderProcessTerminated(CefRefPtr<CefBrowser>, TerminationStatus,
                                 int, const CefString& error) override {
    if (!stopping) wire::Emit(wire::Lost, id_, error);
  }
  bool OnProcessMessageReceived(CefRefPtr<CefBrowser> browser, CefRefPtr<CefFrame> frame,
                                CefProcessId source, CefRefPtr<CefProcessMessage> message) override {
    if (source != PID_RENDERER || message->GetName() != "sharpite.post" ||
        !frame || !frame->IsMain() || !frame->IsValid() ||
        !browsers.contains(id_) || !browser->IsSame(browsers.at(id_)) ||
        frame->GetIdentifier() != browser->GetMainFrame()->GetIdentifier() ||
        !allowed_.contains(Origin(frame->GetURL()))) return false;
    const auto args = message->GetArgumentList();
    if (args->GetSize() != 1 || args->GetType(0) != VTYPE_STRING) return false;
    wire::Emit(wire::Message, id_, args->GetString(0), frame->GetURL());
    return true;
  }
  void OnAfterCreated(CefRefPtr<CefBrowser> browser) override {
    browsers.emplace(id_, browser);
#if defined(OS_WIN)
    if (GetParent(browser->GetHost()->GetWindowHandle()) != reinterpret_cast<HWND>(parent_)) {
      wire::Emit(wire::Fatal, id_, "Chromium could not attach to its Windows parent window.");
      return;
    }
#else
    // CEF can run page scripts even if X11 rejected the native window.
    // Confirm that the child actually belongs to the requested GTK surface.
    if (!surface_) {
      ::Window root{}, parent{}, *children = nullptr;
      unsigned count = 0;
      const auto child = browser->GetHost()->GetWindowHandle();
      const auto valid = XQueryTree(cef_get_xdisplay(), child, &root, &parent, &children, &count);
      if (children) XFree(children);
      if (!valid || parent != parent_) {
        wire::Emit(wire::Fatal, id_, "Chromium could not attach to its X11 parent window.");
        return;
      }
    }
#endif
    // Version 9 permits streamed middleware responses with an unknown length.
    wire::Emit(wire::Open, id_, "sharpite-browser/9");
    auto pending = opening.extract(id_);
    if (stopping) {
      browser->GetHost()->CloseBrowser(true);
      return;
    }
    if (!pending.empty())
      for (const auto& frame : pending.mapped()) Execute(frame);
  }

#if defined(OS_WIN)
  bool DoClose(CefRefPtr<CefBrowser> browser) override {
    // Let page-initiated closes go through the parent's normal close policy.
    // Once approved, sending another WM_CLOSE to the parent would deadlock.
    if (!stopping && !closing.contains(id_)) return false;
    return CefPostTask(TID_UI, new DetachWindow(browser));
  }
#endif

  void OnBeforeClose(CefRefPtr<CefBrowser>) override {
#if defined(OS_WIN)
    closing.erase(id_);
#endif
    browsers.erase(id_);
    if (surface_) surface_->Stop();
    surfaces.erase(id_);
    if (!stopping) wire::Emit(wire::Close, id_);
    if (stopping && browsers.empty() && opening.empty()) CefQuitMessageLoop();
  }

 private:
  const int id_;
  const uintptr_t parent_;
  const CefRefPtr<wayland::Surface> surface_;
  const bool remote_;
  const bool middleware_;
  const std::string origin_;
  const std::set<std::string> allowed_;
  const std::set<std::string> resources_;
  const std::string entry_;
  const bool vite_middleware_;
  IMPLEMENT_REFCOUNTING(Client);
};

template<typename T>
bool Positive(const std::string& value, T& result) {
  const auto end = value.data() + value.size();
  auto parsed = std::from_chars(value.data(), end, result);
  return parsed.ec == std::errc{} && parsed.ptr == end && result > 0;
}

void Create(const wire::Frame& frame) {
  auto value = CefParseJSON(frame.text, JSON_PARSER_RFC);
  if (!value || value->GetType() != VTYPE_DICTIONARY || browsers.contains(frame.window) || opening.contains(frame.window)) {
    wire::Emit(wire::Fatal, frame.window, "Invalid browser configuration.");
    return;
  }
  auto options = value->GetDictionary();
  uintptr_t parent = 0;
  const CefRect bounds(0, 0, options->GetInt("width"), options->GetInt("height"));
  const int scale = options->GetInt("scale");
  if (frame.window <= 0 || !Positive(options->GetString("parent"), parent) ||
      !options->GetList("origins") || options->GetType("remote") != VTYPE_BOOL ||
      options->GetType("profile") != VTYPE_STRING || options->GetString("url").empty() ||
      bounds.IsEmpty() || (wayland::Enabled() && !wayland::ValidSize(bounds.width, bounds.height, scale))) {
    wire::Emit(wire::Fatal, frame.window, "Invalid Chromium configuration or unsupported window size.");
    return;
  }
  CefRefPtr<wayland::Surface> surface;
  CefWindowInfo window;
#if defined(OS_WIN)
  window.SetAsChild(reinterpret_cast<HWND>(parent), bounds);
#else
  if (wayland::Enabled()) {
    window.SetAsWindowless(0);
    surface = new wayland::Surface(frame.window, bounds.width, bounds.height, scale);
    surfaces.emplace(frame.window, surface);
  } else window.SetAsChild(parent, bounds);
#endif
  window.runtime_style = CEF_RUNTIME_STYLE_ALLOY;
  auto extra = CefDictionaryValue::Create();
  extra->SetString("bridge", frame.data);
  extra->SetList("origins", options->GetList("origins")->Copy());
  const auto url = options->GetString("url");
  const std::string key = options->GetString("profile");
  const bool development = options->GetBool("viteAssetMiddleware");
  auto& profile = (development ? development_profiles : profiles)[key];
  if (!profile) {
    CefRequestContextSettings settings;
    if (!development && !key.empty()) CefString(&settings.cache_path) = cache_root + "/" + key;
    profile = CefRequestContext::CreateContext(settings, nullptr);
  }
  CefBrowserSettings settings;
  // A fresh profile initializes asynchronously. Resize and close requests may
  // arrive before OnAfterCreated, especially for temporary windows.
  opening.try_emplace(frame.window);
  bool accepted = CefBrowserHost::CreateBrowser(window,
    new Client(frame.window, options, parent, surface), url, settings, extra, profile);
  if (!accepted) {
    opening.erase(frame.window);
    surfaces.erase(frame.window);
    wire::Emit(wire::Failed, frame.window, "Could not create Chromium child window.");
  }
}

void Execute(const wire::Frame& frame) {
  if (frame.kind == wire::Open) return Create(frame);
  const auto found = browsers.find(frame.window);
  if (found == browsers.end()) {
    if (auto it = opening.find(frame.window); it != opening.end()) {
      if (frame.kind == wire::Input && it->second.size() >= 128 &&
          (frame.text.starts_with("4 ") || (frame.text.starts_with("1 ") && frame.text.ends_with(" 0 0")))) return;
      if (frame.kind == wire::Resize && !it->second.empty() && it->second.back().kind == wire::Resize)
        it->second.pop_back();
      it->second.push_back(frame);
    }
    return;
  }
  auto browser = found->second;
  auto host = browser->GetHost();
  switch (frame.kind) {
    case wire::Resize: {
      int height = 0;
      if (frame.number <= 0 || !Positive(frame.text, height)) {
        wire::Emit(wire::Fatal, frame.window, "Invalid Chromium resize.");
        break;
      }
#if defined(OS_WIN)
      SetWindowPos(host->GetWindowHandle(), nullptr, 0, 0, frame.number, height,
                   SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
#else
      if (wayland::Enabled()) {
        int scale = 0;
        if (!Positive(frame.data, scale) || !wayland::ValidSize(frame.number, height, scale)) {
          wire::Emit(wire::Fatal, frame.window, "Unsupported Wayland window size or scale.");
          break;
        }
        surfaces.at(frame.window)->Resize(frame.number, height, scale);
        host->NotifyScreenInfoChanged();
        host->WasResized();
        break;
      }
      auto display = cef_get_xdisplay();
      XResizeWindow(display, host->GetWindowHandle(), frame.number, height);
      XFlush(display);
#endif
      host->NotifyMoveOrResizeStarted();
      break;
    }
    case wire::Input:
      if (wayland::Enabled() && surfaces.contains(frame.window)) surfaces.at(frame.window)->Input(host, frame.text);
      break;
    case wire::Close:
#if defined(OS_WIN)
      // A page-initiated close may have already passed DoClose.
      if (host->IsReadyToBeClosed()) {
        DestroyWindow(host->GetWindowHandle());
        break;
      }
      closing.insert(frame.window);
#endif
      host->CloseBrowser(true);
      break;
    case wire::Send: {
      auto message = CefProcessMessage::Create("sharpite.send");
      message->GetArgumentList()->SetString(0, frame.text);
      browser->GetMainFrame()->SendProcessMessage(PID_RENDERER, message);
      break;
    }
    case wire::Reload: browser->ReloadIgnoreCache(); break;
    case wire::Zoom: host->SetZoomLevel(std::log(frame.number / 100.0) / std::log(1.2)); break;
    case wire::Back: browser->GoBack(); break;
    case wire::Forward: browser->GoForward(); break;
    case wire::Print: host->Print(); break;
    case wire::Inspect: host->ShowDevTools(CefWindowInfo(), new Inspector(), CefBrowserSettings(), CefPoint()); break;
    case wire::Clear: {
      auto context = host->GetRequestContext();
      // CEF 156 invokes this callback even when the caller provides a null value.
      if (frame.number & 1) context->ClearHttpCache(new CacheClearCompletion());
      if (frame.number & 2) context->GetCookieManager(nullptr)->DeleteCookies("", "", nullptr);
      break;
    }
  }
}

// Bound queued input even when CEF temporarily stops servicing the UI thread.
std::counting_semaphore<256> input_slots(256);
class Command final : public CefTask {
 public:
  explicit Command(wire::Frame frame) : frame_(std::move(frame)) {}
  void Execute() override {
    if (frame_.kind == wire::Input) input_slots.release();
    if (frame_.kind) return ::Execute(frame_);
    stopping = true;
    if (browsers.empty() && opening.empty()) return CefQuitMessageLoop();
    auto remaining = browsers;
    for (const auto& entry : remaining) entry.second->GetHost()->CloseBrowser(true);
  }
 private:
  const wire::Frame frame_;
  IMPLEMENT_REFCOUNTING(Command);
};

class AssetReadReply final : public CefTask {
 public:
  explicit AssetReadReply(wire::Frame frame) : frame_(std::move(frame)) {}
  void Execute() override { assets::Resource::CompleteRead(std::move(frame_)); }
 private:
  wire::Frame frame_;
  IMPLEMENT_REFCOUNTING(AssetReadReply);
};

void Receive() {
  wire::Frame frame{};
  while (wire::ReadFrame(frame)) {
    if (frame.kind == wire::Asset || frame.kind == wire::FileAsset || frame.kind == wire::AssetMiddleware)
      assets::Resource::Complete(std::move(frame));
    else if (frame.kind == wire::AssetBodyRead) CefPostTask(TID_IO, new AssetReadReply(std::move(frame)));
    else {
      const bool input = frame.kind == wire::Input;
      if (input) input_slots.acquire();
      if (!CefPostTask(TID_UI, new Command(std::move(frame))) && input) input_slots.release();
    }
  }
  CefPostTask(TID_UI, new Command(wire::Frame{}));
}
}  // namespace

#if defined(OS_LINUX)
NO_STACK_PROTECTOR
#endif
int RunBrowser(const CefMainArgs& args, void* sandbox_info, const std::string& directory) {
  CefRefPtr<renderer::App> app = new renderer::App();
  int result = CefExecuteProcess(args, app, sandbox_info);
  if (result >= 0) return result;
#if defined(OS_LINUX)
  signal(SIGPIPE, SIG_IGN);
#endif
  CefSettings settings;
  settings.command_line_args_disabled = true;
  settings.windowless_rendering_enabled = wayland::Enabled();
  settings.log_severity = LOGSEVERITY_WARNING;
  CefString(&settings.resources_dir_path) = directory;
  CefString(&settings.locales_dir_path) = directory + "/locales";
#if defined(OS_WIN)
  auto root = _wgetenv(L"SHARPITE_CEF_CACHE");
  if (root) cache_root = CefString(root).ToString();
#else
  auto root = getenv("SHARPITE_CEF_CACHE");
  if (root) cache_root = root;
#endif
  if (cache_root.empty()) return 1;
  CefString(&settings.root_cache_path) = cache_root;
  CefString(&settings.log_file) = cache_root + "/browser.log";
  if (!CefInitialize(args, settings, app, sandbox_info)) {
    const int code = CefGetExitCode();
    if (code == CEF_RESULT_CODE_PROFILE_IN_USE || code == CEF_RESULT_CODE_NORMAL_EXIT_PROCESS_NOTIFIED)
      wire::Emit(wire::Fatal, 0, "Chromium is already running for this app ID. Use single-instance activation or a distinct app ID.");
    else wire::Emit(wire::Fatal, 0, "Chromium initialization failed. Check browser.log in the app's Chromium directory.");
    return code;
  }
  std::optional<wire::Output> writer;
  if (wayland::Enabled()) wire::output = &writer.emplace();
  std::thread reader(Receive);
  CefRunMessageLoop();
  reader.join();
  profiles.clear();
  development_profiles.clear();
  // Only an orderly shutdown with no remaining windows may use the CEF cleanup budget.
  if (stopping && browsers.empty() && opening.empty()) wire::Emit(wire::Finalizing, 0);
  CefShutdown();
  wire::output = nullptr;
  return 0;
}
