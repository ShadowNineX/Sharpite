#include "sharpite.hpp"
#include <WebView2.h>
#include <commdlg.h>
#include <cwctype>
#include <dwmapi.h>
#include <filesystem>
#include <map>
#include <memory>
#include <set>
#include <shellapi.h>
#include <shellscalingapi.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <shobjidl.h>
#include <string>
#include <string_view>
#include <vector>
#include <windows.h>
#include <wrl.h>
using Microsoft::WRL::Callback;
using Microsoft::WRL::ComPtr;
static sp_event_fn events;
static sp_asset_fn assets;
static bool chromium;
static std::wstring userDataFolder;
static HWND dispatchWindow;
static DPI_AWARENESS_CONTEXT previousDpiContext;
static bool quitting;
static HICON appIcon, smallAppIcon;
static NOTIFYICONDATAW tray = {sizeof(tray)};
static HMENU trayMenu;
static UINT taskbarCreated;
static bool temporaryTray;
static int lastTheme = -1;
struct Window {
  int id;
  bool transparent = false;
  bool borderless = false;
  int titleBarTheme = SP_THEME_SYSTEM;
  HWND maximizeRegion = nullptr;
  bool maximizeHover = false;
  bool toggleMaximize = false;
  bool fullscreen = false, resizable = true;
  int minWidth = 0, minHeight = 0, maxWidth = 0, maxHeight = 0;
  DWORD savedStyle = 0;
  WINDOWPLACEMENT savedPlacement = {sizeof(WINDOWPLACEMENT)};
  HWND hwnd;
  std::wstring url, script;
  ComPtr<ICoreWebView2Controller> controller;
  ComPtr<ICoreWebView2> web;
  HMENU menu = nullptr;
  HACCEL accelerators = nullptr;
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
class FileDropTarget final : public IDropTarget {
  ULONG refs = 1;
  int id;
  bool acceptable = false;
  static bool supports(IDataObject *data) {
    FORMATETC fmt = {CF_HDROP, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL};
    return data && data->QueryGetData(&fmt) == S_OK;
  }

public:
  explicit FileDropTarget(int windowId) : id(windowId) {}
  HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void **out) override {
    if (!out)
      return E_POINTER;
    *out = nullptr;
    if (iid == IID_IUnknown || iid == IID_IDropTarget) {
      *out = static_cast<IDropTarget *>(this);
      AddRef();
      return S_OK;
    }
    return E_NOINTERFACE;
  }
  ULONG STDMETHODCALLTYPE AddRef() override {
    return InterlockedIncrement(&refs);
  }
  ULONG STDMETHODCALLTYPE Release() override {
    ULONG n = InterlockedDecrement(&refs);
    if (!n)
      delete this;
    return n;
  }
  HRESULT STDMETHODCALLTYPE DragEnter(IDataObject *data, DWORD, POINTL,
                                      DWORD *effect) override {
    acceptable = supports(data);
    *effect = acceptable && (*effect & DROPEFFECT_COPY) ? DROPEFFECT_COPY
                                                        : DROPEFFECT_NONE;
    return S_OK;
  }
  HRESULT STDMETHODCALLTYPE DragOver(DWORD, POINTL, DWORD *effect) override {
    *effect = acceptable && (*effect & DROPEFFECT_COPY) ? DROPEFFECT_COPY
                                                        : DROPEFFECT_NONE;
    return S_OK;
  }
  HRESULT STDMETHODCALLTYPE DragLeave() override {
    acceptable = false;
    return S_OK;
  }
  HRESULT STDMETHODCALLTYPE Drop(IDataObject *data, DWORD, POINTL,
                                 DWORD *effect) override {
    DWORD allowed = *effect;
    *effect = DROPEFFECT_NONE;
    acceptable = false;
    if (!(allowed & DROPEFFECT_COPY) || !supports(data))
      return S_OK;
    FORMATETC fmt = {CF_HDROP, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL};
    STGMEDIUM medium{};
    if (FAILED(data->GetData(&fmt, &medium)))
      return S_OK;
    std::vector<std::wstring> paths;
    HDROP drop = static_cast<HDROP>(medium.hGlobal);
    UINT count = DragQueryFileW(drop, 0xFFFFFFFF, nullptr, 0);
    for (UINT i = 0; i < count; ++i) {
      UINT len = DragQueryFileW(drop, i, nullptr, 0);
      if (!len || len >= 32768)
        continue;
      std::wstring path(len + 1, L'\0');
      if (DragQueryFileW(drop, i, path.data(), len + 1)) {
        path.resize(len);
        if (!PathIsRelativeW(path.c_str()))
          paths.push_back(std::move(path));
      }
    }
    ReleaseStgMedium(&medium);
    if (!paths.empty())
      *effect = DROPEFFECT_COPY;
    for (auto &path : paths) {
      auto it = windows.find(id);
      if (it == windows.end() || !it->second->drops)
        break;
      emit(id, SP_FILE_DROP, path);
    }
    return S_OK;
  }
};
static int readTheme() {
  DWORD value = 1, size = sizeof(value);
  return RegGetValueW(HKEY_CURRENT_USER,
                      L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\P"
                      L"ersonalize",
                      L"AppsUseLightTheme", RRF_RT_REG_DWORD, nullptr, &value,
                      &size) == ERROR_SUCCESS
             ? (value == 0 ? 1 : 0)
             : -1;
}
static bool applyTitleBarTheme(HWND hwnd, int theme) {
  HIGHCONTRASTW contrast = {sizeof(contrast)};
  const bool highContrast =
      SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(contrast), &contrast, 0) &&
      (contrast.dwFlags & HCF_HIGHCONTRASTON);
  BOOL dark = !highContrast && (theme == SP_THEME_DARK ||
                               (theme == SP_THEME_SYSTEM && readTheme() == 1));
  // DWMWA_USE_IMMERSIVE_DARK_MODE is absent from older SDK headers.
  constexpr DWORD immersiveDarkMode = 20;
  return SUCCEEDED(DwmSetWindowAttribute(hwnd, immersiveDarkMode, &dark, sizeof(dark)));
}
extern "C" {
static void removeTray();
}
static int keyCode(const std::wstring &key) {
  if (key.size() == 1 && ((key[0] >= L'A' && key[0] <= L'Z') ||
                          (key[0] >= L'0' && key[0] <= L'9')))
    return key[0];
  if (key.size() >= 2 && key[0] == L'F') {
    wchar_t *end = nullptr;
    long n = wcstol(key.c_str() + 1, &end, 10);
    if (*end == 0 && n >= 1 && n <= 24)
      return VK_F1 + static_cast<int>(n) - 1;
  }
  return 0;
}
static HMENU makeMenu(const char *input,
                      std::vector<ACCEL> *accelerators = nullptr) {
  HMENU m = accelerators ? CreateMenu() : CreatePopupMenu();
  if (!m)
    return nullptr;
  std::vector<HMENU> levels{m};
  std::wstring all = wide(input);
  size_t start = 0;
  int index = 0;
  while (start < all.size()) {
    size_t end = all.find(L'\n', start);
    auto label =
        all.substr(start, end == std::wstring::npos ? end : end - start);
    if (!label.empty() && label.back() == L'\r')
      label.pop_back();
    int depth = 0, flags = 0, modifiers = 0;
    std::wstring key;
    size_t t1 = label.find(L'\t'), t2, t3, t4;
    if (t1 != std::wstring::npos &&
        (t2 = label.find(L'\t', t1 + 1)) != std::wstring::npos &&
        (t3 = label.find(L'\t', t2 + 1)) != std::wstring::npos &&
        (t4 = label.find(L'\t', t3 + 1)) != std::wstring::npos) {
      try {
        depth = std::stoi(label.substr(0, t1));
        flags = std::stoi(label.substr(t1 + 1, t2 - t1 - 1));
        modifiers = std::stoi(label.substr(t2 + 1, t3 - t2 - 1));
      } catch (...) {
        DestroyMenu(m);
        return nullptr;
      }
      key = label.substr(t3 + 1, t4 - t3 - 1);
      label = label.substr(t4 + 1);
    } else if (label == L"-")
      flags = 1;
    if (depth < 0 || static_cast<size_t>(depth) >= levels.size() ||
        index > 64000) {
      DestroyMenu(m);
      return nullptr;
    }
    levels.resize(depth + 1);
    HMENU parent = levels.back();
    UINT f = (flags & 1) ? MF_SEPARATOR : MF_STRING;
    if (flags & 16)
      f |= MF_GRAYED;
    if (flags & 8)
      f |= MF_CHECKED;
    HMENU sub = nullptr;
    if (flags & 2) {
      sub = CreatePopupMenu();
      if (!sub) {
        DestroyMenu(m);
        return nullptr;
      }
      f |= MF_POPUP;
    }
    if (!AppendMenuW(parent, f,
                     sub ? reinterpret_cast<UINT_PTR>(sub) : 1000 + index,
                     label.c_str())) {
      if (sub)
        DestroyMenu(sub);
      DestroyMenu(m);
      return nullptr;
    }
    if (sub)
      levels.push_back(sub);
    int vk = keyCode(key);
    if (accelerators && vk && !(flags & (1 | 2 | 16))) {
      ACCEL ac{};
      ac.fVirt = FVIRTKEY | ((modifiers & 1) ? FALT : 0) |
                 ((modifiers & 2) ? FCONTROL : 0) |
                 ((modifiers & 4) ? FSHIFT : 0);
      ac.key = static_cast<WORD>(vk);
      ac.cmd = static_cast<WORD>(1000 + index);
      if (!(modifiers & 8))
        accelerators->push_back(ac);
    }
    ++index;
    if (end == std::wstring::npos)
      break;
    start = end + 1;
  }
  return m;
}
// WebView2 owns a child HWND, so a hit test on the parent alone cannot see
// the HTML caption button. This sibling supplies just the OS hit target.
static LRESULT CALLBACK maximizeProc(HWND h, UINT msg, WPARAM wp, LPARAM lp) {
  auto parent = GetParent(h);
  auto w = reinterpret_cast<Window *>(GetWindowLongPtrW(parent, GWLP_USERDATA));
  if (!w)
    return DefWindowProcW(h, msg, wp, lp);
  switch (msg) {
  case WM_NCHITTEST:
    return HTMAXBUTTON;
  case WM_ERASEBKGND:
    return 1;
  case WM_NCMOUSEMOVE:
    if (!w->maximizeHover) {
      w->maximizeHover = true;
      TRACKMOUSEEVENT tracking = {sizeof(tracking), TME_LEAVE | TME_NONCLIENT, h, 0};
      TrackMouseEvent(&tracking);
      emit(w->id, SP_MAXIMIZE_HOVER, L"enter");
    }
    break;
  case WM_NCMOUSELEAVE:
    w->maximizeHover = false;
    emit(w->id, SP_MAXIMIZE_HOVER, L"leave");
    break;
  case WM_NCLBUTTONDOWN:
    SetCapture(h);
    return 0;
  case WM_LBUTTONUP:
    if (GetCapture() == h) {
      ReleaseCapture();
      RECT area;
      GetClientRect(h, &area);
      POINT pt = {static_cast<short>(LOWORD(lp)), static_cast<short>(HIWORD(lp))};
      if (PtInRect(&area, pt))
        PostMessageW(parent, WM_SYSCOMMAND,
                     w->toggleMaximize && IsZoomed(parent) ? SC_RESTORE : SC_MAXIMIZE, 0);
    }
    return 0;
  }
  return DefWindowProcW(h, msg, wp, lp);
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
  if (msg == WM_HOTKEY && h == dispatchWindow) {
    emit(0, SP_HOTKEY, std::to_wstring(static_cast<int>(wp)));
    return 0;
  }
  if ((msg == WM_SETTINGCHANGE || msg == WM_THEMECHANGED) && w && !w->borderless)
    applyTitleBarTheme(h, w->titleBarTheme);
  if ((msg == WM_SETTINGCHANGE || msg == WM_THEMECHANGED) &&
      h == dispatchWindow) {
    int theme = readTheme();
    if (theme >= 0 && theme != lastTheme) {
      lastTheme = theme;
      emit(0, SP_THEME_CHANGED, theme ? L"dark" : L"light");
    }
  }
  if (temporaryTray && h == dispatchWindow &&
      ((msg == WM_APP + 2 &&
        (lp == NIN_BALLOONHIDE || lp == NIN_BALLOONTIMEOUT ||
         lp == NIN_BALLOONUSERCLICK)) ||
       (msg == WM_TIMER && wp == 42))) {
    KillTimer(h, 42);
    removeTray();
    temporaryTray = false;
    return 0;
  }
  // Explorer broadcasts TaskbarCreated to every top-level window. Only
  // the dispatch window owns the icon. Refresh it if the shell retained it.
  if (taskbarCreated && msg == taskbarCreated && h == dispatchWindow && tray.hWnd) {
    if (Shell_NotifyIconW(NIM_MODIFY, &tray) || Shell_NotifyIconW(NIM_ADD, &tray)) {
      if (!temporaryTray)
        emit(0, SP_TRAY_READY);
    } else {
      const bool persistent = !temporaryTray;
      if (temporaryTray)
        KillTimer(h, 42);
      temporaryTray = false;
      removeTray();
      if (persistent)
        emit(0, SP_TRAY_LOST);
    }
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
  case WM_DPICHANGED: {
    const RECT &bounds = *reinterpret_cast<const RECT *>(lp);
    SetWindowPos(h, nullptr, bounds.left, bounds.top, bounds.right - bounds.left,
                 bounds.bottom - bounds.top, SWP_NOZORDER | SWP_NOACTIVATE);
    return 0;
  }
  case WM_GETMINMAXINFO: {
    if (w->fullscreen)
      break;
    auto m = reinterpret_cast<MINMAXINFO *>(lp);
    UINT dpi = GetDpiForWindow(h);
    if (w->minWidth)
      m->ptMinTrackSize.x = MulDiv(w->minWidth, dpi, 96);
    if (w->minHeight)
      m->ptMinTrackSize.y = MulDiv(w->minHeight, dpi, 96);
    if (w->maxWidth)
      m->ptMaxTrackSize.x = MulDiv(w->maxWidth, dpi, 96);
    if (w->maxHeight)
      m->ptMaxTrackSize.y = MulDiv(w->maxHeight, dpi, 96);
    return 0;
  }
  case WM_SHOWWINDOW:
  case WM_ACTIVATE:
    emit(w->id, SP_WINDOW_CHANGED);
    break;
  case WM_MOVE:
    emit(w->id, SP_WINDOW_CHANGED);
    if (w->controller)
      w->controller->NotifyParentWindowPositionChanged();
    break;
  case WM_NCHITTEST:
    if (w->borderless && w->resizable && !w->fullscreen && !IsZoomed(h)) {
      RECT bounds;
      GetWindowRect(h, &bounds);
      const int x = static_cast<short>(LOWORD(lp));
      const int y = static_cast<short>(HIWORD(lp));
      int edge = MulDiv(6, GetDpiForWindow(h), 96);
      bool left = x < bounds.left + edge, right = x >= bounds.right - edge;
      if (y < bounds.top + edge)
        return left ? HTTOPLEFT : right ? HTTOPRIGHT : HTTOP;
      if (y >= bounds.bottom - edge)
        return left ? HTBOTTOMLEFT : right ? HTBOTTOMRIGHT : HTBOTTOM;
      return left ? HTLEFT : right ? HTRIGHT : HTCLIENT;
    }
    break;
  case WM_ERASEBKGND:
    if (w->transparent) {
      RECT area;
      GetClientRect(h, &area);
      FillRect(reinterpret_cast<HDC>(wp), &area, static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH)));
      return 1;
    }
    break;
  case WM_NCCALCSIZE:
    if (w->borderless && wp) {
      if (IsZoomed(h) && !w->fullscreen) {
        MONITORINFO info = {sizeof(info)};
        if (GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &info))
          reinterpret_cast<NCCALCSIZE_PARAMS *>(lp)->rgrc[0] = info.rcWork;
      }
      return 0;
    }
    break;
  case WM_SIZE:
    emit(w->id, SP_WINDOW_CHANGED);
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
    if (w->drops) {
      w->drops = false;
      RevokeDragDrop(h);
    }
    if (w->accelerators)
      DestroyAcceleratorTable(w->accelerators);
    SetWindowLongPtrW(h, GWLP_USERDATA, 0);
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
    windows.erase(id);
    emit(id, SP_CLOSED);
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
int sp_abi_version() { return SP_ABI_VERSION; }
SP int sp_startup(const char *shortcut, const char *target, int enable) {
  if (!shortcut || !target || enable < -1 || enable > 1)
    return -1;
  auto path = wide(shortcut), exe = wide(target);
  if (PathIsRelativeW(path.c_str()) || PathIsRelativeW(exe.c_str()))
    return -1;
  DWORD attr = GetFileAttributesW(path.c_str());
  bool exists = attr != INVALID_FILE_ATTRIBUTES;
  if (!exists && GetLastError() != ERROR_FILE_NOT_FOUND &&
      GetLastError() != ERROR_PATH_NOT_FOUND)
    return -1;
  if (exists &&
      (attr & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)))
    return -1;
  ComPtr<IShellLinkW> link;
  if (FAILED(CoCreateInstance(CLSID_ShellLink, nullptr, CLSCTX_INPROC_SERVER,
                              IID_PPV_ARGS(&link))))
    return -1;
  ComPtr<IPersistFile> file;
  if (FAILED(link.As(&file)))
    return -1;
  if (exists) {
    wchar_t actual[32768] = {}, arguments[32768] = {};
    if (FAILED(file->Load(path.c_str(), STGM_READ)) ||
        FAILED(link->GetPath(actual, 32768, nullptr, SLGP_RAWPATH)) ||
        FAILED(link->GetArguments(arguments, 32768)) || *arguments ||
        _wcsicmp(actual, exe.c_str()) != 0)
      return -1;
  }
  if (enable == -1)
    return exists ? 1 : 0;
  if (!enable)
    return !exists || DeleteFileW(path.c_str()) ? 0 : -1;
  if (exists)
    return 1;
  GUID guid;
  wchar_t suffix[40];
  if (FAILED(CoCreateGuid(&guid)) || !StringFromGUID2(guid, suffix, 40))
    return -1;
  auto temporary = path + suffix + L".tmp";
  if (FAILED(link->SetPath(exe.c_str())) ||
      FAILED(file->Save(temporary.c_str(), TRUE)))
    return -1;
  if (!MoveFileW(temporary.c_str(), path.c_str())) {
    DeleteFileW(temporary.c_str());
    return -1;
  }
  return 1;
}
int sp_theme() { return readTheme(); }
int sp_hotkey(int index, int modifiers, const char *key) {
  if (!dispatchWindow || index < 0 || index > 0xBFFF)
    return 0;
  if (!key)
    return UnregisterHotKey(dispatchWindow, index) != FALSE;
  int vk = keyCode(wide(key));
  if (!vk || (modifiers & ~15))
    return 0;
  UINT flags = ((modifiers & 1) ? MOD_ALT : 0) |
               ((modifiers & 2) ? MOD_CONTROL : 0) |
               ((modifiers & 4) ? MOD_SHIFT : 0) |
               ((modifiers & 8) ? MOD_WIN : 0) | MOD_NOREPEAT;
  return RegisterHotKey(dispatchWindow, index, flags, vk) != FALSE;
}
int sp_context_menu(int id, const char *menu) {
  auto it = windows.find(id);
  if (it == windows.end())
    return 0;
  HMENU m = makeMenu(menu);
  if (!m)
    return 0;
  POINT p;
  GetCursorPos(&p);
  SetForegroundWindow(it->second->hwnd);
  int action = TrackPopupMenu(m, TPM_RETURNCMD | TPM_NONOTIFY, p.x, p.y, 0,
                              it->second->hwnd, nullptr);
  DestroyMenu(m);
  if (action >= 1000)
    emit(id, SP_CONTEXT, std::to_wstring(action - 1000));
  return 1;
}
int sp_extra(int id, int kind, int a, const char *text) {
  auto it = windows.find(id);
  if (it == windows.end())
    return 0;
  auto w = it->second;
  switch (kind) {
  case SP_TITLE_BAR_THEME:
    if (a < SP_THEME_SYSTEM || a > SP_THEME_DARK || w->borderless ||
        !applyTitleBarTheme(w->hwnd, a))
      return 0;
    w->titleBarTheme = a;
    return 1;
  case SP_DROPS: {
    bool enable = a != 0;
    if (enable == w->drops)
      return 1;
    ComPtr<ICoreWebView2Controller4> controller4;
    if (w->controller &&
        (FAILED(w->controller.As(&controller4)) ||
         FAILED(controller4->put_AllowExternalDrop(enable ? FALSE : TRUE))))
      return 0;
    if (enable) {
      auto target = new FileDropTarget(id);
      HRESULT hr = RegisterDragDrop(w->hwnd, target);
      target->Release();
      if (FAILED(hr)) {
        if (controller4)
          controller4->put_AllowExternalDrop(TRUE);
        return 0;
      }
      w->drops = true;
    } else {
      if (FAILED(RevokeDragDrop(w->hwnd))) {
        if (controller4)
          controller4->put_AllowExternalDrop(FALSE);
        return 0;
      }
      w->drops = false;
    }
    return 1;
  }
  case SP_FLASH: {
    FLASHWINFO f = {
        sizeof(f), w->hwnd,
        static_cast<DWORD>(a ? FLASHW_TRAY | FLASHW_TIMERNOFG : FLASHW_STOP), 0,
        0};
    FlashWindowEx(&f);
    return 1;
  }
  case SP_PROGRESS: {
    ComPtr<ITaskbarList3> tb;
    if (FAILED(CoCreateInstance(CLSID_TaskbarList, nullptr,
                                CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&tb))) ||
        FAILED(tb->HrInit()))
      return 0;
    TBPFLAG state = a == -1   ? TBPF_NOPROGRESS
                    : a == -2 ? TBPF_INDETERMINATE
                              : TBPF_NORMAL;
    if (a < -2 || a > 100)
      return 0;
    if (FAILED(tb->SetProgressState(w->hwnd, state)))
      return 0;
    return a < 0 || SUCCEEDED(tb->SetProgressValue(w->hwnd, a, 100));
  }
  case SP_BADGE: {
    ComPtr<ITaskbarList3> tb;
    if (FAILED(CoCreateInstance(CLSID_TaskbarList, nullptr,
                                CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&tb))) ||
        FAILED(tb->HrInit()))
      return 0;
    if (!text || !*text)
      return SUCCEEDED(tb->SetOverlayIcon(w->hwnd, nullptr, L""));
    auto label = wide(text);
    HDC screen = GetDC(nullptr), dc = CreateCompatibleDC(screen);
    HBITMAP bmp = CreateCompatibleBitmap(screen, 32, 32),
            mask = CreateBitmap(32, 32, 1, 1, nullptr);
    if (!dc || !bmp || !mask) {
      if (dc)
        DeleteDC(dc);
      if (bmp)
        DeleteObject(bmp);
      if (mask)
        DeleteObject(mask);
      ReleaseDC(nullptr, screen);
      return 0;
    }
    auto old = SelectObject(dc, bmp);
    RECT r = {0, 0, 32, 32};
    HBRUSH bg = CreateSolidBrush(RGB(205, 35, 45));
    FillRect(dc, &r, bg);
    DeleteObject(bg);
    SetBkMode(dc, TRANSPARENT);
    SetTextColor(dc, RGB(255, 255, 255));
    DrawTextW(dc, label.c_str(), -1, &r,
              DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
    SelectObject(dc, old);
    ICONINFO ii = {};
    ii.fIcon = TRUE;
    ii.hbmColor = bmp;
    ii.hbmMask = mask;
    HICON icon = CreateIconIndirect(&ii);
    HRESULT hr =
        icon ? tb->SetOverlayIcon(w->hwnd, icon, label.c_str()) : E_FAIL;
    if (icon)
      DestroyIcon(icon);
    DeleteObject(bmp);
    DeleteObject(mask);
    DeleteDC(dc);
    ReleaseDC(nullptr, screen);
    return SUCCEEDED(hr);
  }
  case SP_BACKDROP: {
    if (a < 0 || a > 3)
      return 0;
    // Legacy DwmEnableBlurBehindWindow only enables alpha composition on
    // modern Windows. Request the transient Acrylic material for blur.
    int backdrop = a == 0 ? 1 : a == 2 ? 2 : 3;
    return SUCCEEDED(DwmSetWindowAttribute(w->hwnd,
                                           static_cast<DWMWINDOWATTRIBUTE>(38),
                                           &backdrop, sizeof(backdrop)));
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
int sp_chromium_mode() {
  if (events)
    return 0;
  chromium = true;
  return 1;
}
uintptr_t sp_chromium_parent(int id, int *width, int *height) {
  auto it = windows.find(id);
  if (!chromium || it == windows.end() || !width || !height)
    return 0;
  HWND parent = it->second->hwnd;
  RECT client;
  if (!GetClientRect(parent, &client))
    return 0;
  *width = client.right - client.left;
  *height = client.bottom - client.top;
  return reinterpret_cast<uintptr_t>(parent);
}
static bool prepareWebViewDataFolder() {
  PWSTR local = nullptr;
  if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_CREATE,
                                  nullptr, &local)))
    return false;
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
    return false;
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
  return !ec;
}
int sp_init(sp_event_fn e, sp_asset_fn a) {
  if (!e || !a || events)
    return 0;
  HRESULT hr = OleInitialize(nullptr);
  if (FAILED(hr))
    return 0;
  if (!chromium && !prepareWebViewDataFolder()) {
    OleUninitialize();
    return 0;
  }
  events = e;
  assets = a;
  // The host can run under dotnet.exe, without a DPI manifest. Keep this
  // change local to the UI thread, before creating any HWND or controller.
  previousDpiContext = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
  taskbarCreated = RegisterWindowMessageW(L"TaskbarCreated");
  WNDCLASSW wc = {};
  wc.lpfnWndProc = windowProc;
  wc.hInstance = GetModuleHandleW(nullptr);
  wc.lpszClassName = L"SharpiteWindow";
  wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
  WNDCLASSW caption = wc;
  caption.lpfnWndProc = maximizeProc;
  caption.lpszClassName = L"SharpiteMaximizeRegion";
  if (!RegisterClassW(&caption) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS)
    return 0;
  if (!RegisterClassW(&wc) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS)
    return 0;
  dispatchWindow = CreateWindowW(wc.lpszClassName, L"", 0, 0, 0, 0, 0, nullptr,
                                 nullptr, wc.hInstance, nullptr);
  return dispatchWindow != nullptr;
}
void sp_app_icon(const char *entry_path, const void *, int) {
  // Both the compiler's ApplicationIcon and a custom .res supply an icon group.
  ExtractIconExW(wide(entry_path).c_str(), 0, &appIcon, &smallAppIcon, 1);
  // A custom Win32Resource may omit icons. Keep the tray usable in that case.
  if (!smallAppIcon)
    smallAppIcon = CopyIcon(appIcon ? appIcon : LoadIconW(nullptr, MAKEINTRESOURCEW(32512)));
}
int sp_app_icon_file(const char *path) {
  auto file = wide(path);
  if (file.empty() || PathIsRelativeW(file.c_str()) ||
      _wcsicmp(PathFindExtensionW(file.c_str()), L".ico") != 0)
    return 0;
  HICON large = static_cast<HICON>(
      LoadImageW(nullptr, file.c_str(), IMAGE_ICON, GetSystemMetrics(SM_CXICON),
                 GetSystemMetrics(SM_CYICON), LR_LOADFROMFILE));
  if (!large)
    return 0;
  HICON smallIcon = static_cast<HICON>(LoadImageW(
      nullptr, file.c_str(), IMAGE_ICON, GetSystemMetrics(SM_CXSMICON),
      GetSystemMetrics(SM_CYSMICON), LR_LOADFROMFILE));
  if (!smallIcon) {
    DestroyIcon(large);
    return 0;
  }
  if (appIcon)
    DestroyIcon(appIcon);
  if (smallAppIcon)
    DestroyIcon(smallAppIcon);
  appIcon = large;
  smallAppIcon = smallIcon;
  return 1;
}
int sp_create_window(int id, const char *title, int width, int height,
                     const char *url, const char *init_js, int transparent,
                     int borderless, const char *profile, int titleBarTheme) {
  if (id <= 0 || windows.count(id))
    return 0;
  std::wstring folder = userDataFolder;
  if (!chromium && profile && *profile) {
    for (const char *p = profile; *p; ++p)
      if (!((*p >= 'a' && *p <= 'z') || (*p >= 'A' && *p <= 'Z') ||
            (*p >= '0' && *p <= '9')))
        return 0;
    folder = (std::filesystem::path(userDataFolder).parent_path() /
              (L"profile-" + wide(profile)))
                 .wstring();
  }
  auto w = std::make_shared<Window>();
  w->id = id;
  w->transparent = transparent != 0;
  w->borderless = borderless != 0;
  w->titleBarTheme = titleBarTheme;
  if (!chromium) {
    w->url = wide(url);
    w->script = wide(init_js);
  }
  const UINT dpi = GetDpiForSystem();
  width = MulDiv(width, dpi, 96);
  height = MulDiv(height, dpi, 96);
  const DWORD style = w->borderless ? WS_POPUP | WS_SYSMENU | WS_MINIMIZEBOX |
                                      WS_MAXIMIZEBOX | WS_THICKFRAME : WS_OVERLAPPEDWINDOW;
  w->hwnd = CreateWindowExW(
      0, L"SharpiteWindow", wide(title).c_str(),
      style | (chromium ? WS_CLIPCHILDREN : 0), CW_USEDEFAULT, CW_USEDEFAULT,
      width, height, nullptr, nullptr, GetModuleHandleW(nullptr), w.get());
  if (!w->hwnd)
    return 0;
  windows[id] = w;
  if (appIcon)
    SendMessageW(w->hwnd, WM_SETICON, ICON_BIG, reinterpret_cast<LPARAM>(appIcon));
  if (smallAppIcon)
    SendMessageW(w->hwnd, WM_SETICON, ICON_SMALL, reinterpret_cast<LPARAM>(smallAppIcon));
  if (w->borderless) {
    MONITORINFO info = {sizeof(info)};
    if (GetMonitorInfoW(MonitorFromWindow(w->hwnd, MONITOR_DEFAULTTOPRIMARY), &info)) {
      auto work = info.rcWork;
      SetWindowPos(w->hwnd, nullptr,
                   work.left + max(0L, (work.right - work.left - width) / 2),
                   work.top + max(0L, (work.bottom - work.top - height) / 2),
                   width, height, SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE);
    }
  }
  if (w->transparent) {
    if (!w->borderless) {
      MARGINS entireClient = {-1, -1, -1, -1};
      DwmExtendFrameIntoClientArea(w->hwnd, &entireClient);
    }
    DWM_BLURBEHIND blur = {};
    blur.dwFlags = DWM_BB_ENABLE | DWM_BB_BLURREGION;
    blur.fEnable = TRUE;
    blur.hRgnBlur = CreateRectRgn(0, 0, -1, -1);
    if (!blur.hRgnBlur) {
      DestroyWindow(w->hwnd);
      return 0;
    }
    HRESULT blurResult = DwmEnableBlurBehindWindow(w->hwnd, &blur);
    DeleteObject(blur.hRgnBlur);
    if (FAILED(blurResult)) {
      DestroyWindow(w->hwnd);
      return 0;
    }
  }
  if (!w->borderless)
    applyTitleBarTheme(w->hwnd, w->titleBarTheme);
  ShowWindow(w->hwnd, SW_SHOW);
  if (chromium)
    return 1;
  HRESULT hr = CreateCoreWebView2EnvironmentWithOptions(
      nullptr, folder.c_str(), nullptr,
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
                          RevokeDragDrop(w->hwnd);
                          w->drops = false;
                          emit(w->id, SP_ERROR,
                               L"WebView2 file drop support unavailable");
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
                      RECT r;
                      GetClientRect(w->hwnd, &r);
                      controller->put_Bounds(r);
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
                                if (!quitting && windows.count(w->id) && windows[w->id].get() == w.get() &&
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
    DestroyWindow(w->hwnd);
    return 0;
  }
  return 1;
}
struct DisplayQuery {
  void *context;
  sp_display_fn reply;
  HMONITOR current;
  UINT windowDpi;
};
static BOOL CALLBACK reportMonitor(HMONITOR monitor, HDC, LPRECT, LPARAM data) {
  auto &query = *reinterpret_cast<DisplayQuery *>(data);
  MONITORINFOEXW m = {};
  m.cbSize = sizeof(m);
  if (!GetMonitorInfoW(monitor, &m))
    return FALSE;
  const auto &r = m.rcMonitor;
  const auto &work = m.rcWork;
  DEVICE_SCALE_FACTOR scale = SCALE_100_PERCENT;
  const bool current = monitor == query.current;
  if (!current && FAILED(GetScaleFactorForMonitor(monitor, &scale)))
    scale = SCALE_100_PERCENT;
  sp_display_info info = {r.left,
                          r.top,
                          r.right - r.left,
                          r.bottom - r.top,
                          work.left,
                          work.top,
                          work.right - work.left,
                          work.bottom - work.top,
                          current ? MulDiv(query.windowDpi, 100, 96)
                                  : static_cast<int>(scale),
                          (m.dwFlags & MONITORINFOF_PRIMARY) != 0,
                          current};
  const auto name = utf8(m.szDevice);
  query.reply(query.context, name.c_str(), &info);
  return TRUE;
}
int sp_displays(int id, void *ctx, sp_display_fn reply) {
  auto it = windows.find(id);
  if (it == windows.end() || quitting)
    return 0;
  auto h = it->second->hwnd;
  DisplayQuery query{ctx, reply, MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST),
                     GetDpiForWindow(h)};
  return EnumDisplayMonitors(nullptr, nullptr, reportMonitor,
                             reinterpret_cast<LPARAM>(&query)) != FALSE;
}
int sp_inspect(int id, sp_window_info *out) {
  auto it = windows.find(id);
  if (it == windows.end() || !out)
    return 0;
  auto w = it->second;
  HWND h = w->hwnd;
  RECT r;
  if (!GetWindowRect(h, &r))
    return 0;
  UINT dpi = GetDpiForWindow(h);
  HWND fg = GetForegroundWindow();
  *out = {};
  out->x = r.left;
  out->y = r.top;
  out->width = MulDiv(r.right - r.left, 96, dpi);
  out->height = MulDiv(r.bottom - r.top, 96, dpi);
  out->visible = IsWindowVisible(h);
  out->focused = fg == h || IsChild(h, fg);
  out->minimized = IsIconic(h);
  out->maximized = IsZoomed(h);
  out->fullscreen = w->fullscreen;
  out->topmost = (GetWindowLongPtrW(h, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
  out->resizable = w->resizable;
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
int sp_control(int id, int cmd, int a, int b, const char *text) {
  auto it = windows.find(id);
  if (it == windows.end() || quitting)
    return 0;
  auto w = it->second;
  HWND h = w->hwnd;
  UINT dpi = GetDpiForWindow(h);
  switch (cmd) {
  case SP_TITLE:
    return SetWindowTextW(h, wide(text).c_str()) != FALSE;
  case SP_SIZE:
    return SetWindowPos(h, nullptr, 0, 0, MulDiv(a, dpi, 96),
                        MulDiv(b, dpi, 96),
                        SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE) != FALSE;
  case SP_POSITION:
    return SetWindowPos(h, nullptr, a, b, 0, 0,
                        SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE) != FALSE;
  case SP_CENTER: {
    RECT r;
    MONITORINFO m = {sizeof(m)};
    if (!GetWindowRect(h, &r) ||
        !GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &m))
      return 0;
    return SetWindowPos(
               h, nullptr,
               m.rcWork.left +
                   (m.rcWork.right - m.rcWork.left - (r.right - r.left)) / 2,
               m.rcWork.top +
                   (m.rcWork.bottom - m.rcWork.top - (r.bottom - r.top)) / 2,
               0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE) != FALSE;
  }
  case SP_FOCUS:
    return SetForegroundWindow(h) != FALSE;
  case SP_TOPMOST: {
    bool ok = SetWindowPos(h, a ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
                           SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE) != FALSE;
    if (ok)
      emit(id, SP_WINDOW_CHANGED);
    return ok;
  }
  case SP_RESIZABLE: {
    w->resizable = a != 0;
    LONG_PTR style = GetWindowLongPtrW(h, GWL_STYLE);
    if (w->fullscreen) {
      if (a)
        w->savedStyle |= WS_THICKFRAME | WS_MAXIMIZEBOX;
      else
        w->savedStyle &= ~(WS_THICKFRAME | WS_MAXIMIZEBOX);
    } else {
      if (a)
        style |= WS_THICKFRAME | WS_MAXIMIZEBOX;
      else
        style &= ~(WS_THICKFRAME | WS_MAXIMIZEBOX);
      SetWindowLongPtrW(h, GWL_STYLE, style);
      SetWindowPos(h, nullptr, 0, 0, 0, 0,
                   SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE |
                       SWP_FRAMECHANGED);
    }
    emit(id, SP_WINDOW_CHANGED);
    return 1;
  }
  case SP_FULLSCREEN: {
    if ((a != 0) == w->fullscreen)
      return 1;
    if (a) {
      MONITORINFO m = {sizeof(m)};
      if (!GetWindowPlacement(h, &w->savedPlacement) ||
          !GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &m))
        return 0;
      if (IsZoomed(h) || IsIconic(h))
        ShowWindow(h, SW_RESTORE);
      w->savedStyle = static_cast<DWORD>(GetWindowLongPtrW(h, GWL_STYLE));
      w->fullscreen = true;
      SetWindowLongPtrW(h, GWL_STYLE,
                        (w->savedStyle & ~WS_OVERLAPPEDWINDOW) | WS_POPUP);
      SetWindowPos(h, nullptr, m.rcMonitor.left, m.rcMonitor.top,
                   m.rcMonitor.right - m.rcMonitor.left,
                   m.rcMonitor.bottom - m.rcMonitor.top,
                   SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    } else {
      w->fullscreen = false;
      SetWindowLongPtrW(h, GWL_STYLE, w->savedStyle);
      SetWindowPlacement(h, &w->savedPlacement);
      SetWindowPos(h, nullptr, 0, 0, 0, 0,
                   SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE |
                       SWP_FRAMECHANGED);
    }
    emit(id, SP_WINDOW_CHANGED);
    return 1;
  }
  case SP_MIN_SIZE:
    w->minWidth = a;
    w->minHeight = b;
    return 1;
  case SP_MAX_SIZE:
    w->maxWidth = a;
    w->maxHeight = b;
    return 1;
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
static void dialogReply(void *ctx, sp_reply_fn reply, int status,
                        const wchar_t *value = nullptr) {
  auto s = utf8(value);
  reply(ctx, status, "text/plain", s.empty() ? nullptr : s.data(),
        static_cast<int>(s.size()));
}
void sp_dialog_ex(int id, int kind, const char *title, const char *text,
                  const char *directory, const char *extensions, void *ctx,
                  sp_reply_fn reply) {
  auto it = windows.find(id);
  HWND owner = it == windows.end() ? nullptr : it->second->hwnd;
  if (!owner || quitting) {
    dialogReply(ctx, reply, 500);
    return;
  }
  if (kind == SP_CONFIRM) {
    int r = MessageBoxW(owner, wide(text).c_str(), wide(title).c_str(),
                        MB_OKCANCEL | MB_ICONQUESTION);
    dialogReply(ctx, reply, r == IDOK ? 200 : r == IDCANCEL ? 204 : 500);
    return;
  }
  ComPtr<IFileDialog> dialog;
  HRESULT hr;
  if (kind == SP_SAVE_FILE)
    hr = CoCreateInstance(CLSID_FileSaveDialog, nullptr, CLSCTX_INPROC_SERVER,
                          IID_PPV_ARGS(&dialog));
  else if (kind == SP_OPEN_FILE || kind == SP_OPEN_FILES || kind == SP_OPEN_FOLDER)
    hr = CoCreateInstance(CLSID_FileOpenDialog, nullptr, CLSCTX_INPROC_SERVER,
                          IID_PPV_ARGS(&dialog));
  else {
    dialogReply(ctx, reply, 500);
    return;
  }
  if (FAILED(hr)) {
    dialogReply(ctx, reply, 500);
    return;
  }
  DWORD options = 0;
  dialog->GetOptions(&options);
  options |= FOS_NOCHANGEDIR | FOS_FORCEFILESYSTEM;
  if (kind == SP_OPEN_FILE || kind == SP_OPEN_FILES)
    options |= FOS_FILEMUSTEXIST;
  if (kind == SP_OPEN_FILES)
    options |= FOS_ALLOWMULTISELECT;
  if (kind == SP_OPEN_FOLDER)
    options |= FOS_PICKFOLDERS;
  dialog->SetOptions(options);
  if (title && *title)
    dialog->SetTitle(wide(title).c_str());
  if (kind == SP_SAVE_FILE && text && *text)
    dialog->SetFileName(wide(text).c_str());
  if (directory && *directory) {
    ComPtr<IShellItem> folder;
    auto path = wide(directory);
    DWORD attributes = GetDriveTypeW(path.substr(0, 3).c_str()) == DRIVE_REMOTE
                           ? INVALID_FILE_ATTRIBUTES
                           : GetFileAttributesW(path.c_str());
    if (attributes != INVALID_FILE_ATTRIBUTES &&
        (attributes & FILE_ATTRIBUTE_DIRECTORY) &&
        SUCCEEDED(SHCreateItemFromParsingName(path.c_str(), nullptr,
                                              IID_PPV_ARGS(&folder))))
      dialog->SetFolder(folder.Get());
  }
  if (kind != SP_OPEN_FOLDER && extensions && *extensions) {
    std::wstring pattern;
    std::wstring ext = wide(extensions);
    size_t start = 0;
    while (start < ext.size()) {
      auto end = ext.find(L',', start);
      auto part = ext.substr(start, end - start);
      if (!part.empty()) {
        if (!pattern.empty())
          pattern += L";";
        pattern += L"*." + part;
      }
      if (end == std::wstring::npos)
        break;
      start = end + 1;
    }
    if (!pattern.empty()) {
      auto label = L"Files (" + pattern + L")";
      COMDLG_FILTERSPEC filter = {label.c_str(), pattern.c_str()};
      if (FAILED(dialog->SetFileTypes(1, &filter))) {
        dialogReply(ctx, reply, 500);
        return;
      }
    }
  }
  hr = dialog->Show(owner);
  if (FAILED(hr)) {
    dialogReply(ctx, reply,
                hr == HRESULT_FROM_WIN32(ERROR_CANCELLED) ? 204 : 500);
    return;
  }
  if (kind == SP_OPEN_FILES) {
    ComPtr<IFileOpenDialog> open;
    ComPtr<IShellItemArray> items;
    DWORD count = 0;
    if (FAILED(dialog.As(&open)) || FAILED(open->GetResults(&items)) ||
        FAILED(items->GetCount(&count)) || !count) {
      dialogReply(ctx, reply, 500);
      return;
    }
    for (DWORD i = 0; i < count; ++i) {
      ComPtr<IShellItem> item;
      PWSTR path = nullptr;
      if (FAILED(items->GetItemAt(i, &item)) ||
          FAILED(item->GetDisplayName(SIGDN_FILESYSPATH, &path))) {
        dialogReply(ctx, reply, 500);
        return;
      }
      dialogReply(ctx, reply, 200, path);
      CoTaskMemFree(path);
    }
    return;
  }
  ComPtr<IShellItem> item;
  PWSTR path = nullptr;
  if (FAILED(dialog->GetResult(&item)) ||
      FAILED(item->GetDisplayName(SIGDN_FILESYSPATH, &path))) {
    dialogReply(ctx, reply, 500);
    return;
  }
  dialogReply(ctx, reply, 200, path);
  CoTaskMemFree(path);
}
void sp_dialog(int id, int kind, const char *title, const char *text, void *ctx,
               sp_reply_fn reply) {
  sp_dialog_ex(id, kind, title, text, nullptr, nullptr, ctx, reply);
}
void sp_clipboard_read(void *ctx, sp_reply_fn reply) {
  if (!OpenClipboard(nullptr)) {
    dialogReply(ctx, reply, 500);
    return;
  }
  HANDLE h = GetClipboardData(CF_UNICODETEXT);
  if (!h) {
    CloseClipboard();
    dialogReply(ctx, reply, 204);
    return;
  }
  auto p = static_cast<const wchar_t *>(GlobalLock(h));
  if (!p) {
    CloseClipboard();
    dialogReply(ctx, reply, 500);
    return;
  }
  const auto capacity = GlobalSize(h) / sizeof(wchar_t);
  const bool valid = wmemchr(p, L'\0', capacity) != nullptr;
  auto s = valid ? utf8(p) : std::string{};
  GlobalUnlock(h);
  CloseClipboard();
  reply(ctx, valid ? 200 : 500, "text/plain", s.data(),
        static_cast<int>(s.size()));
}
int sp_clipboard_write(const char *text) {
  HGLOBAL h = nullptr;
  if (text) {
    auto s = wide(text);
    h = GlobalAlloc(GMEM_MOVEABLE, (s.size() + 1) * sizeof(wchar_t));
    if (!h)
      return 0;
    void *p = GlobalLock(h);
    if (!p) {
      GlobalFree(h);
      return 0;
    }
    memcpy(p, s.c_str(), (s.size() + 1) * sizeof(wchar_t));
    GlobalUnlock(h);
  }
  if (!OpenClipboard(dispatchWindow)) {
    if (h)
      GlobalFree(h);
    return 0;
  }
  bool ok = EmptyClipboard() != FALSE;
  if (ok && h) {
    if (SetClipboardData(CF_UNICODETEXT, h))
      h = nullptr;
    else
      ok = false;
  }
  CloseClipboard();
  if (h)
    GlobalFree(h);
  return ok;
}
int sp_open_url(const char *url) {
  auto u = wide(url);
  return reinterpret_cast<INT_PTR>(ShellExecuteW(nullptr, L"open", u.c_str(),
                                                 nullptr, nullptr,
                                                 SW_SHOWNORMAL)) > 32;
}
void sp_send(int id, const char *m) {
  auto it = windows.find(id);
  if (it != windows.end() && it->second->web)
    it->second->web->PostWebMessageAsString(wide(m).c_str());
}
void sp_run() {
  MSG m;
  while (GetMessageW(&m, nullptr, 0, 0) > 0) {
    bool handled = false;
    HWND root = GetAncestor(m.hwnd, GA_ROOT);
    for (auto &entry : windows)
      if (entry.second->hwnd == root && entry.second->accelerators &&
          TranslateAcceleratorW(root, entry.second->accelerators, &m)) {
        handled = true;
        break;
      }
    if (handled)
      continue;
    TranslateMessage(&m);
    DispatchMessageW(&m);
  }
  if (previousDpiContext)
    SetThreadDpiAwarenessContext(previousDpiContext);
  OleUninitialize();
}
void sp_wake() {
  if (dispatchWindow)
    PostMessageW(dispatchWindow, WM_APP + 1, 0, 0);
}
static void removeTray() {
  if (tray.hWnd) {
    Shell_NotifyIconW(NIM_DELETE, &tray);
    tray.hWnd = nullptr;
  }
  if (tray.hIcon && tray.hIcon != smallAppIcon)
    DestroyIcon(tray.hIcon);
  tray.hIcon = nullptr;
  if (trayMenu) {
    DestroyMenu(trayMenu);
    trayMenu = nullptr;
  }
}
void sp_quit() {
  quitting = true;
  while (!windows.empty())
    DestroyWindow(windows.begin()->second->hwnd);
  removeTray();
  if (smallAppIcon)
    DestroyIcon(smallAppIcon);
  if (appIcon)
    DestroyIcon(appIcon);
  smallAppIcon = appIcon = nullptr;
  PostQuitMessage(0);
}
void sp_show(int id) {
  auto i = windows.find(id);
  if (i != windows.end()) {
    auto hwnd = i->second->hwnd;
    ShowWindow(hwnd, IsIconic(hwnd) ? SW_RESTORE : SW_SHOW);
    SetForegroundWindow(hwnd);
  }
}
void sp_hide(int id) {
  auto i = windows.find(id);
  if (i != windows.end())
    ShowWindow(i->second->hwnd, SW_HIDE);
}
void sp_maximize_region(int id, int left, int top, int right, int bottom,
                        int toggle) {
  auto found = windows.find(id);
  if (found == windows.end() || quitting || !found->second->borderless)
    return;
  auto w = found->second;
  w->toggleMaximize = toggle != 0;
  RECT client, clipped, requested = {left, top, right, bottom};
  GetClientRect(w->hwnd, &client);
  if (!IntersectRect(&clipped, &client, &requested)) {
    if (w->maximizeRegion) {
      DestroyWindow(w->maximizeRegion);
      w->maximizeRegion = nullptr;
      w->maximizeHover = false;
    }
    return;
  }
  if (!w->maximizeRegion) {
    w->maximizeRegion = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_LAYERED, L"SharpiteMaximizeRegion",
        L"", WS_CHILD | WS_CLIPSIBLINGS, 0, 0, 0, 0, w->hwnd, nullptr,
        GetModuleHandleW(nullptr), nullptr);
    // A completely zero-alpha layered window would also pass through input.
    if (w->maximizeRegion && !SetLayeredWindowAttributes(w->maximizeRegion, 0, 1, LWA_ALPHA)) {
      DestroyWindow(w->maximizeRegion);
      w->maximizeRegion = nullptr;
    }
  }
  if (w->maximizeRegion)
    SetWindowPos(w->maximizeRegion, HWND_TOP, clipped.left, clipped.top,
                 clipped.right - clipped.left, clipped.bottom - clipped.top,
                 SWP_NOACTIVATE | SWP_SHOWWINDOW);
}

void sp_window_action(int id, int action) {
  auto it = windows.find(id);
  if (it == windows.end() || quitting)
    return;
  HWND h = it->second->hwnd;
  switch (action) {
  case SP_DRAG: {
    POINT p;
    if (it->second->borderless && (GetAsyncKeyState(VK_LBUTTON) & 0x8000) &&
        GetCursorPos(&p)) {
      ReleaseCapture();
      PostMessageW(h, WM_NCLBUTTONDOWN, HTCAPTION, MAKELPARAM(p.x, p.y));
    }
    break;
  }
  case SP_MINIMIZE: ShowWindow(h, SW_MINIMIZE); break;
  case SP_MAXIMIZE: ShowWindow(h, SW_MAXIMIZE); break;
  case SP_RESTORE: ShowWindow(h, SW_RESTORE); break;
  case SP_TOGGLE_MAXIMIZE: ShowWindow(h, IsZoomed(h) ? SW_RESTORE : SW_MAXIMIZE); break;
  }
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
  if (temporaryTray) {
    KillTimer(dispatchWindow, 42);
    temporaryTray = false;
  }
  removeTray();
  trayMenu = makeMenu(menu);
  if (!trayMenu)
    return 0;
  tray.hWnd = dispatchWindow;
  tray.uID = 1;
  tray.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
  tray.uCallbackMessage = WM_APP + 2;
  tray.hIcon = *icon ? static_cast<HICON>(
                           LoadImageW(nullptr, wide(icon).c_str(), IMAGE_ICON,
                                      0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE))
                     : smallAppIcon;
  wcsncpy_s(tray.szTip, wide(tip).c_str(), _TRUNCATE);
  if (tray.hIcon && Shell_NotifyIconW(NIM_ADD, &tray))
    return 1;
  removeTray();
  return 0;
}
int sp_menu(int id, const char *menu) {
  auto i = windows.find(id);
  if (i == windows.end())
    return 0;
  std::vector<ACCEL> accelerators;
  HMENU m = makeMenu(menu, &accelerators);
  if (!m)
    return 0;
  HACCEL table =
      accelerators.empty()
          ? nullptr
          : CreateAcceleratorTableW(accelerators.data(),
                                    static_cast<int>(accelerators.size()));
  if (!accelerators.empty() && !table) {
    DestroyMenu(m);
    return 0;
  }
  if (!SetMenu(i->second->hwnd, m)) {
    if (table)
      DestroyAcceleratorTable(table);
    DestroyMenu(m);
    return 0;
  }
  if (i->second->menu)
    DestroyMenu(i->second->menu);
  i->second->menu = m;
  if (i->second->accelerators)
    DestroyAcceleratorTable(i->second->accelerators);
  i->second->accelerators = table;
  DrawMenuBar(i->second->hwnd);
  return 1;
}
int sp_notify(const char *title, const char *body) {
  if (!tray.hWnd) {
    tray = {sizeof(tray)};
    tray.hWnd = dispatchWindow;
    tray.uID = 1;
    tray.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    tray.uCallbackMessage = WM_APP + 2;
    tray.hIcon = smallAppIcon
                     ? smallAppIcon
                     : CopyIcon(LoadIconW(nullptr, MAKEINTRESOURCEW(32512)));
    if (!Shell_NotifyIconW(NIM_ADD, &tray)) {
      removeTray();
      return SP_NOTIFICATION_UNAVAILABLE;
    }
    temporaryTray = true;
  }
  QUERY_USER_NOTIFICATION_STATE state{};
  const bool quiet = SUCCEEDED(SHQueryUserNotificationState(&state)) &&
                     state != QUNS_ACCEPTS_NOTIFICATIONS;
  tray.uFlags = NIF_INFO;
  wcsncpy_s(tray.szInfoTitle, wide(title).c_str(), _TRUNCATE);
  wcsncpy_s(tray.szInfo, wide(body).c_str(), _TRUNCATE);
  const BOOL submitted = Shell_NotifyIconW(NIM_MODIFY, &tray);
  tray.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
  if (!submitted) {
    if (temporaryTray) {
      removeTray();
      temporaryTray = false;
    }
    return SP_NOTIFICATION_UNAVAILABLE;
  }
  if (temporaryTray)
    SetTimer(dispatchWindow, 42, 30000, nullptr);
  return quiet ? SP_NOTIFICATION_QUIET : SP_NOTIFICATION_SUBMITTED;
}
void sp_alert(int id, const char *title, const char *body) {
  auto i = windows.find(id);
  if (i == windows.end() || quitting)
    return;
  MessageBoxW(i->second->hwnd, wide(body).c_str(), wide(title).c_str(), MB_OK);
}
void sp_pick_file(int id, void *ctx, sp_reply_fn reply) {
  sp_dialog_ex(id, SP_OPEN_FILE, nullptr, nullptr, nullptr, nullptr, ctx, reply);
}
}
