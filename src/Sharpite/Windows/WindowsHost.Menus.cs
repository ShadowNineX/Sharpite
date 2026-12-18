using System.Globalization;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

internal static partial class WindowsHost
{
    private static WindowsTray? tray;
    private static string? labels;
    private static bool opening;
    private static HWND anchor;

    private static WindowsTray Tray => tray ??= new(dispatcher, WindowsIcons.Small);

    internal static NotificationResult Notify(string title, string body) => Tray.Notify(title, body);

    internal static int SetTray(string tip, string path, string menu)
    {
        if (quitting || !Tray.Set(tip, path)) return 0;
        labels = menu;
        HideMenu();
        return 1;
    }

    internal static int SetMenu(int id, string items)
    {
        if (Find(id) is not { } frame) return 0;
        var (menu, accelerators) = WindowsMenu.Create(items, true);
        if (menu == 0) return 0;
        var old = PInvoke.GetMenu(frame.Handle);
        if (!PInvoke.SetMenu(frame.Handle, (HMENU)menu))
        {
            WindowsMenu.Destroy(menu, accelerators);
            return 0;
        }
        WindowsMenu.Destroy((nint)old, (nint)frame.Accelerators);
        frame.Accelerators = (HACCEL)accelerators;
        PInvoke.DrawMenuBar(frame.Handle);
        return 1;
    }

    private static void CloseTray()
    {
        labels = null;
        HideMenu();
        tray?.Dispose();
        tray = null;
    }

    private static void HideMenu()
    {
        if (anchor.IsNull) return;
        var previous = anchor;
        anchor = default;
        Native.sp_winui_hide();
        PInvoke.DestroyWindow(previous);
    }

    private static void Select(int id, int action)
    {
        if (!quitting && action >= 1000) Emit(id, 7, (action - 1000).ToString(CultureInfo.InvariantCulture));
    }

    // TrackPopupMenu and XAML can pump messages. Keep the menu alive until they return.
    private static unsafe void ShowTray() // sonda-ignore: cs/unsafe-code -- TPM_PARAMS is an optional native pointer.
    {
        if (opening || labels is null || !PInvoke.GetCursorPos(out var cursor)) return;
        var (menu, _) = WindowsMenu.Create(labels, false);
        if (menu == 0) return;
        opening = true;
        try
        {
            var owner = (HWND)dispatcher;
            PInvoke.SetForegroundWindow(owner);
            HideMenu();
            if (WindowsAppRuntime.EnsureLoaded())
            {
                var popup = PInvoke.CreateWindowEx(WINDOW_EX_STYLE.WS_EX_TOOLWINDOW, "STATIC", "", WINDOW_STYLE.WS_POPUP,
                    cursor.X, cursor.Y, 1, 1, owner, null, null, null);
                if (!popup.IsNull)
                {
                    bool shown = Native.sp_winui_show(dispatcher, (nint)popup, menu) != 0;
                    if (shown) anchor = popup;
                    else PInvoke.DestroyWindow(popup);
                    if (quitting) HideMenu();
                    if (shown || quitting) return;
                }
            }
            int action = (int)PInvoke.TrackPopupMenu((HMENU)menu,
                TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY,
                cursor.X, cursor.Y, 0, owner, null);
            PInvoke.PostMessage(owner, PInvoke.WM_NULL, default, default);
            Select(0, action);
        }
        finally
        {
            WindowsMenu.Destroy(menu, 0);
            opening = false;
        }
    }

    private static bool Dispatch(uint msg, WPARAM wp, LPARAM lp)
    {
        if (taskbarCreated != 0 && msg == taskbarCreated)
        {
            if (tray?.Restore() is bool restored) Emit(0, restored ? 10 : 9);
            return true;
        }
        switch (msg)
        {
            case PInvoke.WM_APP + 1: Emit(0, 1); return true;
            case PInvoke.WM_HOTKEY: Emit(0, 18, ((int)(nuint)wp).ToString(CultureInfo.InvariantCulture)); return true;
            case PInvoke.WM_COMMAND: Select(0, (int)(nuint)wp); return true;
            case PInvoke.WM_TIMER when (nuint)wp == 42: tray?.Expire(); return true;
            case PInvoke.WM_APP + 2:
                if ((uint)(nint)lp == PInvoke.WM_RBUTTONUP) ShowTray();
                else if ((uint)(nint)lp is PInvoke.NIN_BALLOONHIDE or PInvoke.NIN_BALLOONTIMEOUT or PInvoke.NIN_BALLOONUSERCLICK)
                    tray?.Expire();
                return true;
            case PInvoke.WM_SETTINGCHANGE:
            case PInvoke.WM_THEMECHANGED:
                int current = WindowsFrame.ReadTheme();
                if (current >= 0 && current != theme)
                {
                    theme = current;
                    Emit(0, 16, theme == 1 ? "dark" : "light");
                }
                break;
            case PInvoke.WM_CLOSE: return true;
        }
        return false;
    }
}
