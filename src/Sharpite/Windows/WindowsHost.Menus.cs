using System.Globalization;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

internal static partial class WindowsHost
{
    private static WindowsTray? tray;
    private static readonly WindowsTrayMenu trayMenu = new();
    private static bool opening, tracking;
    private static HWND anchor;

    private static WindowsTray Tray => tray ??= new(dispatcher, WindowsIcons.Small);

    internal static NotificationResult Notify(string title, string body) => Tray.Notify(title, body);

    internal static bool TryGetTrayBounds(out RECT bounds)
    {
        bounds = default;
        return tray?.TryGetBounds(out bounds) == true;
    }

    internal static int SetTray(string tip, string path, string menu)
    {
        if (quitting || !Tray.Set(tip, path)) return 0;
        ReplaceTrayMenu(menu);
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
        ReplaceTrayMenu(null);
        tray?.Dispose();
        tray = null;
    }

    private static void ReplaceTrayMenu(string? labels)
    {
        trayMenu.Replace(labels);
        if (tracking) PInvoke.EndMenu();
        HideMenu();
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
        if (opening || trayMenu.Labels is not { } labels || !PInvoke.GetCursorPos(out var cursor)) return;
        nint generation = trayMenu.Generation;
        var (menu, _) = WindowsMenu.Create(labels, false);
        if (menu == 0) return;
        opening = true;
        try
        {
            var owner = (HWND)dispatcher;
            PInvoke.SetForegroundWindow(owner);
            HideMenu();
            if (!trayMenu.IsCurrent(generation)) return;
            if (WindowsAppRuntime.EnsureLoaded())
            {
                var popup = PInvoke.CreateWindowEx(WINDOW_EX_STYLE.WS_EX_TOOLWINDOW, "STATIC", "", WINDOW_STYLE.WS_POPUP,
                    cursor.X, cursor.Y, 1, 1, owner, null, null, null);
                if (!popup.IsNull)
                {
                    bool shown = Native.sp_winui_show(dispatcher, (nint)popup, menu, generation) != 0;
                    if (shown) anchor = popup;
                    else PInvoke.DestroyWindow(popup);
                    if (!trayMenu.IsCurrent(generation)) HideMenu();
                    if (shown || !trayMenu.IsCurrent(generation)) return;
                }
            }
            if (!trayMenu.IsCurrent(generation)) return;
            tracking = true;
            int action = (int)PInvoke.TrackPopupMenu((HMENU)menu,
                TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY,
                cursor.X, cursor.Y, 0, owner, null);
            PInvoke.PostMessage(owner, PInvoke.WM_NULL, default, default);
            if (trayMenu.IsCurrent(generation)) Select(0, action);
        }
        finally
        {
            WindowsMenu.Destroy(menu, 0);
            tracking = opening = false;
        }
    }

    private static bool Dispatch(uint msg, WPARAM wp, LPARAM lp)
    {
        if (taskbarCreated != 0 && msg == taskbarCreated)
        {
            foreach (var frame in frames.Values) frame.QueueTaskbarRefresh();
            if (tray?.Restore() is bool restored) Emit(0, restored ? 10 : 9);
            return true;
        }
        switch (msg)
        {
            case PInvoke.WM_APP + 1: Emit(0, 1); return true;
            case PInvoke.WM_HOTKEY: WindowsShortcuts.Press(wp, lp); return true;
            case PInvoke.WM_APP + 3:
                if (trayMenu.IsCurrent((nint)lp)) Select(0, (int)(nuint)wp);
                return true;
            case PInvoke.WM_TIMER when (nuint)wp == 42: tray?.Expire(); return true;
            case PInvoke.WM_TIMER when (nuint)wp == WindowsShortcuts.ReleaseTimer: WindowsShortcuts.Poll(); return true;
            case PInvoke.WM_WTSSESSION_CHANGE: WindowsShortcuts.SessionChanged(wp); return true;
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
            case PInvoke.WM_NCDESTROY: WindowsShortcuts.Detach(); break;
        }
        return false;
    }
}

// A popup may outlive its menu and a replacement can have identical labels but different actions.
internal sealed class WindowsTrayMenu
{
    internal string? Labels { get; private set; }
    internal nint Generation { get; private set; }

    internal void Replace(string? labels)
    {
        Labels = labels;
        Generation++;
    }

    internal bool IsCurrent(nint generation) => Labels is not null && Generation == generation;
}
