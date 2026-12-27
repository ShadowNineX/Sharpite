using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static class WindowsWindow
{
    private static HWND Handle(int id) => (HWND)Native.sp_win32_window(id);

    internal static bool SetTaskbarVisible(int id, bool visible) =>
        WindowsHost.Find(id)?.SetTaskbarVisible(visible) == true;

    internal static bool? GetInputEnabled(int id)
    {
        HWND hwnd = Handle(id);
        return hwnd.IsNull ? null : (bool)PInvoke.IsWindowEnabled(hwnd);
    }

    internal static bool SetInputEnabled(int id, bool enabled)
    {
        if (WindowsHost.Find(id) is not { } frame || frame.Handle.IsNull) return false;
        HWND hwnd = frame.Handle;
        if ((bool)PInvoke.IsWindowEnabled(hwnd) != enabled)
            PInvoke.EnableWindow(hwnd, enabled);
        // EnableWindow sends messages synchronously and returns the previous disabled state.
        return ReferenceEquals(WindowsHost.Find(id), frame) && frame.Handle == hwnd &&
            (bool)PInvoke.IsWindowEnabled(hwnd) == enabled;
    }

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
        if (WindowsHost.Find(id)?.IsNativeChild == true && command is not (WindowControl.Title or WindowControl.Focus)) return false;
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
                return WindowsHost.Find(id)?.Resize(a, b) == true;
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
                if (WindowsHost.Find(id) is { } frame) return frame.SetTopmost(a != 0);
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

    internal static bool Place(int id, WindowAnchor anchor, bool constrain)
    {
        if (WindowsHost.Find(id)?.IsNativeChild == true) return false;
        HWND hwnd = Handle(id);
        if (hwnd.IsNull) return false;
        const MONITOR_FROM_FLAGS nearest = MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST;
        RECT icon = default;
        HMONITOR display;
        if (WindowPositioner.UsesTray(anchor))
        {
            if (!WindowsHost.TryGetTrayBounds(out icon)) return false;
            display = PInvoke.MonitorFromRect(in icon, nearest);
        }
        else display = PInvoke.MonitorFromWindow(hwnd, nearest);
        MONITORINFO monitor = new() { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (!PInvoke.GetMonitorInfo(display, ref monitor)) return false;

        var dpi = PInvoke.GetDpiForWindow(hwnd);
        if (!PlaceFrame(hwnd, anchor, constrain, monitor.rcWork, icon)) return false;
        // A move to the tray can cross displays. WM_DPICHANGED can resize and reposition the frame.
        return dpi == PInvoke.GetDpiForWindow(hwnd) || PlaceFrame(hwnd, anchor, constrain, monitor.rcWork, icon);
    }

    private static unsafe bool PlaceFrame(HWND hwnd, WindowAnchor anchor, bool constrain, RECT work, RECT icon) // sonda-ignore: cs/unsafe-code -- DWM writes the visible frame to a caller-owned RECT.
    {
        if (!PInvoke.GetWindowRect(hwnd, out var outer) || work.right <= work.left || work.bottom <= work.top) return false;
        RECT visible = default;
        if (!PInvoke.IsWindowVisible(hwnd) ||
            PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &visible, (uint)sizeof(RECT)).Failed ||
            visible.right <= visible.left || visible.bottom <= visible.top) visible = outer;
        var geometry = new PlacementGeometry(Rectangle(work), Rectangle(icon), visible.right - visible.left,
            visible.bottom - visible.top, outer.left - visible.left, outer.top - visible.top);
        var (x, y) = WindowPositioner.Locate(anchor, geometry, constrain);
        return PInvoke.SetWindowPos(hwnd, default, x, y, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
    }

    private static PlacementRect Rectangle(RECT rect) => new(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top);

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
        if (WindowsHost.Find(id)?.IsNativeChild == true) return;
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
