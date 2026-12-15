#include "sharpite.hpp"
#include <WebView2.h>
#include <commdlg.h>
#include <cwctype>
#include <filesystem>
#include <map>
#include <memory>
#include <shellapi.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <string>
#include <vector>
#include <windows.h>
#include <wrl.h>
using Microsoft::WRL::Callback;
using Microsoft::WRL::ComPtr;
static sp_event_fn events;
static sp_asset_fn assets;
static std::wstring userDataFolder;
static HWND dispatchWindow;
static bool quitting;
static NOTIFYICONDATAW tray = {sizeof(tray)};
static HMENU trayMenu;
static UINT taskbarCreated;
struct Window {
  int id;
  HWND hwnd;
  std::wstring url, script;
  ComPtr<ICoreWebView2Controller> controller;
  ComPtr<ICoreWebView2> web;
  HMENU menu = nullptr;
  EventRegistrationToken navigating{}, completed{}, message{}, popup{},
      resource{};
};
static std::map<int, std::shared_ptr<Window>> windows;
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
static HMENU makeMenu(const char *input) {
  HMENU m = CreatePopupMenu();
  std::wstring all = wide(input);
  size_t start = 0;
  int index = 0;
  while (start < all.size()) {
    size_t end = all.find(L'\n', start);
    auto label =
        all.substr(start, end == std::wstring::npos ? end : end - start);
    if (!label.empty() && label.back() == L'\r')
      label.pop_back();
    AppendMenuW(m, label == L"-" ? MF_SEPARATOR : MF_STRING, 1000 + index,
                label.c_str());
    ++index;
    if (end == std::wstring::npos)
      break;
    start = end + 1;
  }
  return m;
}
static LRESULT CALLBACK windowProc(HWND h, UINT msg, WPARAM wp, LPARAM lp) {
  auto w = reinterpret_cast<Window *>(GetWindowLongPtrW(h, GWLP_USERDATA));
  if (msg == WM_NCCREATE) {
    w = static_cast<Window *>(
        reinterpret_cast<CREATESTRUCTW *>(lp)->lpCreateParams);
    SetWindowLongPtrW(h, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(w));
  }
  if (msg == WM_APP + 1) {
    emit(0, SP_WAKE);
    return 0;
  }
  if (msg == taskbarCreated && tray.hWnd) {
    if (!Shell_NotifyIconW(NIM_ADD, &tray))
      emit(0, SP_TRAY_LOST);
    return 0;
  }
  if (msg == WM_APP + 2 && lp == WM_RBUTTONUP && trayMenu) {
    POINT p;
    GetCursorPos(&p);
    SetForegroundWindow(h);
    int action = TrackPopupMenu(trayMenu, TPM_RETURNCMD | TPM_NONOTIFY, p.x,
                                p.y, 0, h, nullptr);
    if (action >= 1000)
      emit(0, SP_MENU, std::to_wstring(action - 1000));
    return 0;
  }
  if (!w)
    return DefWindowProcW(h, msg, wp, lp);
  switch (msg) {
  case WM_SIZE:
    if (w->controller) {
      RECT r;
      GetClientRect(h, &r);
      w->controller->put_Bounds(r);
    }
    return 0;
  case WM_COMMAND:
    if (LOWORD(wp) >= 1000)
      emit(w->id, SP_MENU, std::to_wstring(LOWORD(wp) - 1000));
    return 0;
  case WM_CLOSE:
    if (!quitting && emit(w->id, SP_CLOSING))
      return 0;
    DestroyWindow(h);
    return 0;
  case WM_DESTROY: {
    int id = w->id;
    auto keep = windows[id];
    SetWindowLongPtrW(h, GWLP_USERDATA, 0);
    if (w->web) {
      w->web->remove_NavigationStarting(w->navigating);
      w->web->remove_NavigationCompleted(w->completed);
      w->web->remove_WebMessageReceived(w->message);
      w->web->remove_NewWindowRequested(w->popup);
      w->web->remove_WebResourceRequested(w->resource);
    }
    if (w->controller)
      w->controller->Close();
    w->web.Reset();
    w->controller.Reset();
    emit(id, SP_CLOSED);
    windows.erase(id);
    return 0;
  }
  }
  return DefWindowProcW(h, msg, wp, lp);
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
int sp_init(sp_event_fn e, sp_asset_fn a) {
  if (!e || !a || events)
    return 0;
  HRESULT hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
  if (FAILED(hr))
    return 0;
  PWSTR local = nullptr;
  if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_CREATE,
                                  nullptr, &local))) {
    CoUninitialize();
    return 0;
  }
  wchar_t executable[32768];
  // During development multiple apps run under dotnet.exe. Use the adapter
  // copied into each app's output folder to keep their webview data separate.
  HMODULE adapter = nullptr;
  GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                         GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                     reinterpret_cast<LPCWSTR>(&events), &adapter);
  DWORD pathLength = GetModuleFileNameW(adapter, executable, 32768);
  if (!pathLength || pathLength >= 32768) {
    CoTaskMemFree(local);
    CoUninitialize();
    return 0;
  }
  unsigned long long hash = 14695981039346656037ull;
  for (DWORD i = 0; i < pathLength; ++i) {
    hash ^= static_cast<unsigned long long>(towlower(executable[i]));
    hash *= 1099511628211ull;
  }
  userDataFolder =
      (std::filesystem::path(local) / L"Sharpite" / std::to_wstring(hash))
          .wstring();
  CoTaskMemFree(local);
  std::error_code ec;
  std::filesystem::create_directories(userDataFolder, ec);
  if (ec) {
    CoUninitialize();
    return 0;
  }
  events = e;
  assets = a;
  taskbarCreated = RegisterWindowMessageW(L"TaskbarCreated");
  WNDCLASSW wc = {};
  wc.lpfnWndProc = windowProc;
  wc.hInstance = GetModuleHandleW(nullptr);
  wc.lpszClassName = L"SharpiteWindow";
  wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
  if (!RegisterClassW(&wc) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS)
    return 0;
  dispatchWindow = CreateWindowW(wc.lpszClassName, L"", 0, 0, 0, 0, 0, nullptr,
                                 nullptr, wc.hInstance, nullptr);
  return dispatchWindow != nullptr;
}
int sp_create(int id, const char *title, int width, int height, const char *url,
              const char *init_js) {
  if (id <= 0 || windows.count(id))
    return 0;
  auto w = std::make_shared<Window>();
  w->id = id;
  w->url = wide(url);
  w->script = wide(init_js);
  w->hwnd = CreateWindowExW(0, L"SharpiteWindow", wide(title).c_str(),
                            WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT,
                            width, height, nullptr, nullptr,
                            GetModuleHandleW(nullptr), w.get());
  if (!w->hwnd)
    return 0;
  windows[id] = w;
  ShowWindow(w->hwnd, SW_SHOW);
  HRESULT hr = CreateCoreWebView2EnvironmentWithOptions(
      nullptr, userDataFolder.c_str(), nullptr,
      Callback<ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler>(
          [w](HRESULT result, ICoreWebView2Environment *env) -> HRESULT {
            if (!windows.count(w->id) || windows[w->id].get() != w.get())
              return S_OK;
            if (FAILED(result) || !env) {
              emit(w->id, SP_ERROR, L"WebView2 environment failed");
              return S_OK;
            }
            ComPtr<ICoreWebView2Environment> keep = env;
            return env->CreateCoreWebView2Controller(
                w->hwnd,
                Callback<
                    ICoreWebView2CreateCoreWebView2ControllerCompletedHandler>(
                    [w, keep](HRESULT result,
                              ICoreWebView2Controller *controller) -> HRESULT {
                      if (!windows.count(w->id) ||
                          windows[w->id].get() != w.get())
                        return S_OK;
                      if (FAILED(result) || !controller) {
                        emit(w->id, SP_ERROR, L"WebView2 controller failed");
                        return S_OK;
                      }
                      w->controller = controller;
                      controller->get_CoreWebView2(&w->web);
                      RECT r;
                      GetClientRect(w->hwnd, &r);
                      controller->put_Bounds(r);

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
                                if (cancel)
                                  a->put_Cancel(TRUE);
                                return S_OK;
                              })
                              .Get(),
                          &w->navigating);
                      w->web->add_NavigationCompleted(
                          Callback<
                              ICoreWebView2NavigationCompletedEventHandler>(
                              [w](ICoreWebView2 *web,
                                  ICoreWebView2NavigationCompletedEventArgs *a)
                                  -> HRESULT {
                                BOOL ok = FALSE;
                                a->get_IsSuccess(&ok);
                                LPWSTR u = nullptr;
                                web->get_Source(&u);
                                if (ok)
                                  emit(w->id, SP_READY, u ? u : L"");
                                else
                                  emit(w->id, SP_ERROR, L"Navigation failed");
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
          })
          .Get());
  if (FAILED(hr)) {
    DestroyWindow(w->hwnd);
    return 0;
  }
  return 1;
}
void sp_send(int id, const char *m) {
  auto it = windows.find(id);
  if (it != windows.end() && it->second->web)
    it->second->web->PostWebMessageAsString(wide(m).c_str());
}
void sp_run() {
  MSG m;
  while (GetMessageW(&m, nullptr, 0, 0) > 0) {
    TranslateMessage(&m);
    DispatchMessageW(&m);
  }
}
void sp_wake() {
  if (dispatchWindow)
    PostMessageW(dispatchWindow, WM_APP + 1, 0, 0);
}
void sp_quit() {
  quitting = true;
  while (!windows.empty())
    DestroyWindow(windows.begin()->second->hwnd);
  if (tray.hWnd) {
    Shell_NotifyIconW(NIM_DELETE, &tray);
    tray.hWnd = nullptr;
  }
  if (trayMenu) {
    DestroyMenu(trayMenu);
    trayMenu = nullptr;
  }
  PostQuitMessage(0);
}
void sp_show(int id) {
  auto i = windows.find(id);
  if (i != windows.end()) {
    ShowWindow(i->second->hwnd, SW_RESTORE);
    SetForegroundWindow(i->second->hwnd);
  }
}
void sp_hide(int id) {
  auto i = windows.find(id);
  if (i != windows.end())
    ShowWindow(i->second->hwnd, SW_HIDE);
}
void sp_close(int id) {
  auto i = windows.find(id);
  if (i != windows.end())
    SendMessageW(i->second->hwnd, WM_CLOSE, 0, 0);
}
void sp_reload(int id) {
  auto i = windows.find(id);
  if (i != windows.end() && i->second->web)
    i->second->web->Reload();
}
int sp_tray(const char *tip, const char *icon, const char *menu) {
  if (tray.hWnd)
    Shell_NotifyIconW(NIM_DELETE, &tray);
  if (trayMenu)
    DestroyMenu(trayMenu);
  trayMenu = makeMenu(menu);
  tray.hWnd = dispatchWindow;
  tray.uID = 1;
  tray.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
  tray.uCallbackMessage = WM_APP + 2;
  tray.hIcon = *icon ? static_cast<HICON>(
                           LoadImageW(nullptr, wide(icon).c_str(), IMAGE_ICON,
                                      0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE))
                     : LoadIconW(nullptr, MAKEINTRESOURCEW(32512));
  if (!tray.hIcon)
    return 0;
  wcsncpy_s(tray.szTip, wide(tip).c_str(), _TRUNCATE);
  return Shell_NotifyIconW(NIM_ADD, &tray) != FALSE;
}
int sp_menu(int id, const char *menu) {
  auto i = windows.find(id);
  if (i == windows.end())
    return 0;
  HMENU m = makeMenu(menu);
  if (!SetMenu(i->second->hwnd, m)) {
    DestroyMenu(m);
    return 0;
  }
  if (i->second->menu)
    DestroyMenu(i->second->menu);
  i->second->menu = m;
  DrawMenuBar(i->second->hwnd);
  return 1;
}
void sp_notify(const char *title, const char *body) {
  if (!tray.hWnd)
    return;
  tray.uFlags = NIF_INFO;
  wcsncpy_s(tray.szInfoTitle, wide(title).c_str(), _TRUNCATE);
  wcsncpy_s(tray.szInfo, wide(body).c_str(), _TRUNCATE);
  Shell_NotifyIconW(NIM_MODIFY, &tray);
  tray.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
}
void sp_alert(int id, const char *title, const char *body) {
  auto i = windows.find(id);
  MessageBoxW(i == windows.end() ? nullptr : i->second->hwnd,
              wide(body).c_str(), wide(title).c_str(), MB_OK);
}
void sp_pick_file(int id, void *ctx, sp_reply_fn reply) {
  wchar_t path[32768] = {};
  OPENFILENAMEW of = {sizeof(of)};
  auto i = windows.find(id);
  of.hwndOwner = i == windows.end() ? nullptr : i->second->hwnd;
  of.lpstrFile = path;
  of.nMaxFile = 32768;
  of.Flags = OFN_FILEMUSTEXIST | OFN_NOCHANGEDIR;
  if (GetOpenFileNameW(&of)) {
    auto s = utf8(path);
    reply(ctx, 200, "text/plain", s.data(), static_cast<int>(s.size()));
  } else
    reply(ctx, 204, "text/plain", nullptr, 0);
}
}
