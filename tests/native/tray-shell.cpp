// Independent Windows SDK ABI probe for the runner's notification area.
#include <windows.h>
#include <shellapi.h>
#include <cstdio>
#include <cwchar>

int main()
{
    const HWND owner = CreateWindowExW(0, L"STATIC", L"", 0, 0, 0, 0, 0,
        nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!owner) return 3;
    const HICON icon = LoadIconW(nullptr, MAKEINTRESOURCEW(32512));
    if (!icon) { DestroyWindow(owner); return 3; }
    NOTIFYICONDATAW data{};
    data.cbSize = static_cast<DWORD>(sizeof(data));
    data.hWnd = owner;
    data.uID = 1;
    data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    data.uCallbackMessage = WM_APP + 2;
    data.hIcon = icon;
    wcscpy_s(data.szTip, _countof(data.szTip), L"Sharpite shell availability test");
    SetLastError(ERROR_SUCCESS);
    const BOOL added = Shell_NotifyIconW(NIM_ADD, &data);
    const DWORD error = GetLastError();
    const BOOL removed = !added || Shell_NotifyIconW(NIM_DELETE, &data);
    const BOOL destroyed = DestroyWindow(owner);
    std::printf("Native shell registration: %s (%lu), NOTIFYICONDATAW size: %zu\n",
        added ? "accepted" : "refused", error, sizeof(data));
    if (!removed || !destroyed) return 3;
    return added ? 0 : 2;
}
