using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static class WindowsWindow
{
    private static HWND Handle(int id) => (HWND)Native.sp_win32_window(id);

    internal static bool Inspect(int id, ref NativeWindowInfo info)
    {
        HWND hwnd = Handle(id);
        if ((nint)hwnd == 0 || !PInvoke.GetWindowRect(hwnd, out var rect)) return false;
        int dpi = (int)PInvoke.GetDpiForWindow(hwnd);
        if (dpi == 0) return false;
        HWND foreground = PInvoke.GetForegroundWindow();
        info.X = rect.left;
        info.Y = rect.top;
        info.Width = PInvoke.MulDiv(rect.right - rect.left, 96, dpi);
        info.Height = PInvoke.MulDiv(rect.bottom - rect.top, 96, dpi);
        info.Visible = PInvoke.IsWindowVisible(hwnd) ? 1 : 0;
        info.Focused = (foreground == hwnd || PInvoke.IsChild(hwnd, foreground)) ? 1 : 0;
        info.Minimized = PInvoke.IsIconic(hwnd) ? 1 : 0;
        info.Maximized = PInvoke.IsZoomed(hwnd) ? 1 : 0;
        info.Topmost = (PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE) & (int)WINDOW_EX_STYLE.WS_EX_TOPMOST) != 0 ? 1 : 0;
        return true;
    }

    internal static bool Control(int id, WindowControl command, int a, int b, string text)
    {
        HWND hwnd = Handle(id);
        if ((nint)hwnd == 0) return false;
        const SET_WINDOW_POS_FLAGS noMove = SET_WINDOW_POS_FLAGS.SWP_NOMOVE;
        const SET_WINDOW_POS_FLAGS noSize = SET_WINDOW_POS_FLAGS.SWP_NOSIZE;
        const SET_WINDOW_POS_FLAGS noZOrder = SET_WINDOW_POS_FLAGS.SWP_NOZORDER;
        const SET_WINDOW_POS_FLAGS noActivate = SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE;
        switch (command)
        {
            case WindowControl.Title: return PInvoke.SetWindowText(hwnd, text);
            case WindowControl.Size:
                int dpi = (int)PInvoke.GetDpiForWindow(hwnd);
                return dpi != 0 && PInvoke.SetWindowPos(hwnd, default, 0, 0,
                    PInvoke.MulDiv(a, dpi, 96), PInvoke.MulDiv(b, dpi, 96), noMove | noZOrder | noActivate);
            case WindowControl.Position:
                return PInvoke.SetWindowPos(hwnd, default, a, b, 0, 0, noSize | noZOrder | noActivate);
            case WindowControl.Center:
                if (!PInvoke.GetWindowRect(hwnd, out var rect)) return false;
                MONITORINFO monitor = new() { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
                if (!PInvoke.GetMonitorInfo(PInvoke.MonitorFromWindow(hwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST), ref monitor)) return false;
                var work = monitor.rcWork;
                return PInvoke.SetWindowPos(hwnd, default,
                    work.left + (work.right - work.left - (rect.right - rect.left)) / 2,
                    work.top + (work.bottom - work.top - (rect.bottom - rect.top)) / 2,
                    0, 0, noSize | noZOrder | noActivate);
            case WindowControl.Focus: return PInvoke.SetForegroundWindow(hwnd);
            case WindowControl.Topmost:
                return PInvoke.SetWindowPos(hwnd, a != 0 ? HWND.HWND_TOPMOST : HWND.HWND_NOTOPMOST, 0, 0, 0, 0, noMove | noSize | noActivate);
            default: return false;
        }
    }

    internal static void Show(int id)
    {
        HWND hwnd = Handle(id);
        if ((nint)hwnd == 0) return;
        PInvoke.ShowWindow(hwnd, PInvoke.IsIconic(hwnd) ? SHOW_WINDOW_CMD.SW_RESTORE : SHOW_WINDOW_CMD.SW_SHOW);
        PInvoke.SetForegroundWindow(hwnd);
    }

    internal static void Hide(int id)
    {
        HWND hwnd = Handle(id);
        if ((nint)hwnd != 0) PInvoke.ShowWindow(hwnd, SHOW_WINDOW_CMD.SW_HIDE);
    }

    internal static void Close(int id)
    {
        HWND hwnd = Handle(id);
        if ((nint)hwnd != 0) PInvoke.SendMessage(hwnd, PInvoke.WM_CLOSE, default, default);
    }

    internal static void Action(int id, WindowAction action)
    {
        HWND hwnd = Handle(id);
        if ((nint)hwnd == 0) return;
        if (action == WindowAction.Drag)
        {
            if ((PInvoke.GetAsyncKeyState((int)VIRTUAL_KEY.VK_LBUTTON) & 0x8000) == 0 || !PInvoke.GetCursorPos(out var point)) return;
            PInvoke.ReleaseCapture();
            nint position = (nint)(uint)((ushort)point.X | ((uint)(ushort)point.Y << 16));
            PInvoke.PostMessage(hwnd, PInvoke.WM_NCLBUTTONDOWN, (WPARAM)(nuint)PInvoke.HTCAPTION, (LPARAM)position);
            return;
        }
        SHOW_WINDOW_CMD command = action switch
        {
            WindowAction.Minimize => SHOW_WINDOW_CMD.SW_MINIMIZE,
            WindowAction.Maximize => SHOW_WINDOW_CMD.SW_MAXIMIZE,
            WindowAction.Restore => SHOW_WINDOW_CMD.SW_RESTORE,
            WindowAction.ToggleMaximize => PInvoke.IsZoomed(hwnd) ? SHOW_WINDOW_CMD.SW_RESTORE : SHOW_WINDOW_CMD.SW_MAXIMIZE,
            _ => SHOW_WINDOW_CMD.SW_HIDE
        };
        if (action is >= WindowAction.Minimize and <= WindowAction.ToggleMaximize) PInvoke.ShowWindow(hwnd, command);
    }
}
