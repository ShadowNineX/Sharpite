#include "winui_tray.hpp"
#undef GetCurrentTime
#include <winrt/Microsoft.UI.Interop.h>
#include <string>
#include <memory>
#include <winrt/Microsoft.UI.Content.h>
#include <winrt/Microsoft.UI.Dispatching.h>
#include <winrt/Microsoft.UI.Xaml.h>
#include <winrt/Microsoft.UI.Xaml.Controls.h>
#include <winrt/Microsoft.UI.Xaml.Controls.Primitives.h>
#include <winrt/Microsoft.UI.Xaml.Hosting.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>

using namespace winrt;
using namespace Microsoft::UI::Xaml;
using namespace Microsoft::UI::Xaml::Controls;
using namespace Microsoft::UI::Xaml::Controls::Primitives;
using namespace Microsoft::UI::Xaml::Hosting;
using namespace Microsoft::UI::Dispatching;

namespace {
struct MenuState {
  HWND anchor = nullptr;
  DispatcherQueueController dispatcher{nullptr};
  WindowsXamlManager manager{nullptr};
  DesktopWindowXamlSource island{nullptr};
  MenuFlyout flyout{nullptr};
};
MenuState state;

std::wstring menuText(HMENU menu, UINT index, MENUITEMINFOW &info) {
  info = {};
  info.cbSize = sizeof(info);
  info.fMask = MIIM_FTYPE | MIIM_STATE | MIIM_ID | MIIM_SUBMENU | MIIM_STRING | MIIM_DATA;
  if (!GetMenuItemInfoW(menu, index, TRUE, &info))
    throw hresult_error(E_FAIL);
  std::wstring text(info.cch + 1, L'\0');
  info.dwTypeData = text.data();
  info.cch = static_cast<UINT>(text.size());
  if (!GetMenuItemInfoW(menu, index, TRUE, &info))
    throw hresult_error(E_FAIL);
  text.resize(info.cch);
  return text;
}

template <typename Items>
void populate(HMENU menu, Items const &items, HWND owner, LPARAM generation) {
  int count = GetMenuItemCount(menu);
  if (count < 0)
    throw hresult_error(E_FAIL);
  for (int i = 0; i < count; ++i) {
    MENUITEMINFOW info{};
    auto label = menuText(menu, static_cast<UINT>(i), info);
    if (info.fType & MFT_SEPARATOR) {
      items.Append(MenuFlyoutSeparator());
      continue;
    }
    if (info.hSubMenu) {
      MenuFlyoutSubItem item;
      item.Text(label);
      item.IsEnabled(!(info.fState & (MFS_DISABLED | MFS_GRAYED)));
      populate(info.hSubMenu, item.Items(), owner, generation);
      items.Append(item);
    } else if (info.dwItemData & 4 || info.fState & MFS_CHECKED) {
      ToggleMenuFlyoutItem item;
      item.Text(label);
      item.IsChecked((info.fState & MFS_CHECKED) != 0);
      item.IsEnabled(!(info.fState & (MFS_DISABLED | MFS_GRAYED)));
      const int id = static_cast<int>(info.wID);
      item.Click([id, owner, generation](auto const &, auto const &) {
        if (id >= 1000 && state.anchor)
          PostMessageW(owner, WM_APP + 3, id, generation);
      });
      items.Append(item);
    } else {
      MenuFlyoutItem item;
      item.Text(label);
      item.IsEnabled(!(info.fState & (MFS_DISABLED | MFS_GRAYED)));
      const int id = static_cast<int>(info.wID);
      item.Click([id, owner, generation](auto const &, auto const &) {
        if (id >= 1000 && state.anchor)
          PostMessageW(owner, WM_APP + 3, id, generation);
      });
      items.Append(item);
    }
  }
}
}

void sp_winui_hide() noexcept {
  try {
    if (state.flyout) state.flyout.Hide();
    state.flyout = nullptr;
    if (state.island) state.island.Close();
    state.island = nullptr;
    if (state.manager) state.manager.Close();
    state.manager = nullptr;
    if (state.dispatcher) state.dispatcher.ShutdownQueue();
    state.dispatcher = nullptr;
  } catch (...) {
  }
  state.anchor = nullptr;
}

int sp_winui_show(HWND owner, HWND anchor, HMENU source, LPARAM generation) noexcept {
  sp_winui_hide();
  if (!owner || !anchor || !source)
    return 0;
  try {
    state.dispatcher = DispatcherQueueController::CreateOnCurrentThread();
    state.manager = WindowsXamlManager::InitializeForCurrentThread();
    state.anchor = anchor;
    state.island = DesktopWindowXamlSource();
    state.island.Initialize(Microsoft::UI::GetWindowIdFromWindow(state.anchor));
    state.island.SiteBridge().MoveAndResize({0, 0, 1, 1});
    Grid target;
    state.island.Content(target);
    state.flyout = MenuFlyout();
    state.flyout.Closed([](auto const &, auto const &) {
      if (state.anchor) ShowWindow(state.anchor, SW_HIDE);
    });
    populate(source, state.flyout.Items(), owner, generation);
    FlyoutShowOptions options;
    options.Placement(FlyoutPlacementMode::TopEdgeAlignedLeft);
    struct OpenState { bool opened = false, failed = false; };
    auto status = std::make_shared<OpenState>();
    auto opened = state.flyout.Opened([status](auto const &, auto const &) { status->opened = true; });
    auto weakFlyout = make_weak(state.flyout);
    auto loaded = target.Loaded([weakFlyout, options, status](auto const &sender, auto const &) {
      try {
        if (auto flyout = weakFlyout.get()) flyout.ShowAt(sender.as<FrameworkElement>(), options);
        else status->failed = true;
      } catch (...) { status->failed = true; }
    });
    ShowWindow(state.anchor, SW_SHOWNOACTIVATE);
    SetForegroundWindow(state.anchor);
    ULONGLONG deadline = GetTickCount64() + 2000;
    while (!status->opened && !status->failed && GetTickCount64() < deadline) {
      MSG msg;
      while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
        if (msg.message == WM_QUIT) {
          PostQuitMessage(static_cast<int>(msg.wParam));
          status->failed = true;
          break;
        }
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
      }
      if (!status->opened && !status->failed)
        MsgWaitForMultipleObjectsEx(0, nullptr, 20, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
    }
    target.Loaded(loaded);
    if (state.flyout) state.flyout.Opened(opened);
    if (!status->opened || status->failed || !state.anchor) {
      sp_winui_hide();
      return false;
    }
    return true;
  } catch (...) {
    sp_winui_hide();
    return false;
  }
}
