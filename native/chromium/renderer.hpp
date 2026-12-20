#pragma once

#include <algorithm>
#include <cstdlib>
#include <list>
#include <set>
#include "include/cef_parser.h"
#include "include/cef_app.h"
#include "include/cef_v8.h"

namespace renderer {
inline std::string Origin(const CefString& url) {
  CefURLParts parts;
  if (!CefParseURL(url, parts)) return {};
  return CefString(&parts.origin).ToString();
}

inline std::set<std::string> Origins(CefRefPtr<CefDictionaryValue> options, const char* key = "origins") {
  std::set<std::string> allowed;
  auto origins = options->GetList(key);
  if (origins) {
    for (size_t i = 0; i < origins->GetSize(); ++i) {
      auto origin = Origin(origins->GetString(i));
      if (!origin.empty()) allowed.insert(origin);
    }
  }
  return allowed;
}

class Post final : public CefV8Handler {
 public:
  bool Execute(const CefString&, CefRefPtr<CefV8Value>, const CefV8ValueList& args,
               CefRefPtr<CefV8Value>&, CefString&) override {
    auto frame = CefV8Context::GetCurrentContext()->GetFrame();
    if (!frame || !frame->IsMain() || args.size() != 1 || !args[0]->IsString()) return true;
    const auto text = args[0]->GetStringValue();
    if (text.length() > 2000000) return true;
    auto message = CefProcessMessage::Create("sharpite.post");
    message->GetArgumentList()->SetString(0, text);
    frame->SendProcessMessage(PID_BROWSER, message);
    return true;
  }
 private:
  IMPLEMENT_REFCOUNTING(Post);
};

class App final : public CefApp, public CefRenderProcessHandler, public CefBrowserProcessHandler {
 public:
  CefRefPtr<CefRenderProcessHandler> GetRenderProcessHandler() override { return this; }

  CefRefPtr<CefBrowserProcessHandler> GetBrowserProcessHandler() override { return this; }
  bool OnAlreadyRunningAppRelaunch(CefRefPtr<CefCommandLine>, const CefString&) override {
    // Sharpite owns activation. Do not open a standalone Chrome window.
    return true;
  }

  void OnBeforeCommandLineProcessing(const CefString& type,
                                     CefRefPtr<CefCommandLine> command) override {
    if (!type.empty()) return;
    command->AppendSwitch("disable-background-networking");
    command->AppendSwitch("disable-component-update");
    command->AppendSwitch("disable-sync");
    command->AppendSwitch("disable-back-forward-cache");
#if defined(OS_LINUX)
    const char* wayland = getenv("SHARPITE_CEF_WAYLAND");
    command->AppendSwitchWithValue("ozone-platform", wayland && std::string(wayland) == "1" ? "wayland" : "x11");
#endif
  }

  void OnBrowserCreated(CefRefPtr<CefBrowser> browser,
                        CefRefPtr<CefDictionaryValue> info) override {
    if (info && info->HasKey("bridge"))
      scripts_.push_back({browser, info->GetString("bridge"), Origins(info), nullptr, nullptr});
  }

  void OnBrowserDestroyed(CefRefPtr<CefBrowser> browser) override {
    auto it = Find(browser);
    if (it != scripts_.end()) scripts_.erase(it);
  }

  void OnContextCreated(CefRefPtr<CefBrowser> browser, CefRefPtr<CefFrame> frame,
                        CefRefPtr<CefV8Context> context) override {
    const auto found = Find(browser);
    if (!frame->IsMain() || found == scripts_.end()) return;
    auto& bridge = *found;
    if (!bridge.allowed.contains(Origin(frame->GetURL()))) return;
    context->GetGlobal()->SetValue("__sharpitePost",
      CefV8Value::CreateFunction("__sharpitePost", new Post()), V8_PROPERTY_ATTRIBUTE_READONLY);
    CefRefPtr<CefV8Value> result;
    CefRefPtr<CefV8Exception> error;
    if (!context->Eval(bridge.script, "sharpite://bridge", 1, result, error)) {
      if (error) fprintf(stderr, "Sharpite bridge initialization failed at line %d\n", error->GetLineNumber());
      return;
    }
    // Capture the original receiver before page scripts run. A later page
    // cannot opt in by creating a global function with the same name.
    bridge.context = context;
    bridge.receive = context->GetGlobal()->GetValue("__sharpiteReceive");
  }

  void OnContextReleased(CefRefPtr<CefBrowser> browser, CefRefPtr<CefFrame>,
                         CefRefPtr<CefV8Context> context) override {
    auto it = Find(browser);
    if (it != scripts_.end() && it->context && it->context->IsSame(context)) {
      it->context = nullptr;
      it->receive = nullptr;
    }
  }

  bool OnProcessMessageReceived(CefRefPtr<CefBrowser> browser, CefRefPtr<CefFrame> frame,
                                CefProcessId source, CefRefPtr<CefProcessMessage> message) override {
    if (source != PID_BROWSER || !frame->IsMain() || message->GetName() != "sharpite.send")
      return false;
    const auto found = Find(browser);
    if (found == scripts_.end()) return false;
    auto context = frame->GetV8Context();
    if (context && found->context && context->IsSame(found->context) && context->Enter()) {
      auto receive = found->receive;
      if (receive && receive->IsFunction())
        receive->ExecuteFunction(nullptr, {CefV8Value::CreateString(message->GetArgumentList()->GetString(0))});
      context->Exit();
    }
    return true;
  }

 private:
  struct Bridge {
    CefRefPtr<CefBrowser> owner;
    CefString script;
    std::set<std::string> allowed;
    CefRefPtr<CefV8Context> context;
    CefRefPtr<CefV8Value> receive;
  };
  // A speculative RenderView can share an ID with the live one. When a
  // redirect is rejected, that view is discarded and the original stays live.
  // Keep the receiver until its exact browser handle or V8 context is retired.
  std::list<Bridge> scripts_;

  std::list<Bridge>::iterator Find(const CefRefPtr<CefBrowser>& browser) {
    return std::find_if(scripts_.begin(), scripts_.end(),
      [&](const Bridge& item) { return item.owner->IsSame(browser); });
  }
  IMPLEMENT_REFCOUNTING(App);
};
}  // namespace renderer
