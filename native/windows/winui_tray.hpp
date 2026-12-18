#pragma once
#include <windows.h>

extern "C" {
// All HWNDs and menus are borrowed. XAML copies menu contents during the call.
__declspec(dllexport) int sp_winui_show(HWND owner, HWND anchor, HMENU source, LPARAM generation) noexcept;
__declspec(dllexport) void sp_winui_hide() noexcept;
}
