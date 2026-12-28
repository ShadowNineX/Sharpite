using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static class WindowsResizeDrag
{
    // Called on the Windows host UI thread for the originating window.
    internal static bool TryStart(int id, int direction)
    {
        uint hitTest = HitTest(direction);
        if (hitTest == 0 || WindowsHost.Find(id) is not { } frame) return false;
        HWND hwnd = frame.Handle;
        if (!TryGetDragPosition(frame, hwnd, out var position)) return false;

        HWND captured = PInvoke.GetCapture();
        if (!captured.IsNull)
        {
            // Release WebView capture only. A capture on the frame can be an ongoing native size or move.
            if (captured == hwnd || !PInvoke.IsChild(hwnd, captured) || !PInvoke.ReleaseCapture()) return false;

            // WM_CAPTURECHANGED can run application code synchronously.
            if (!PInvoke.GetCapture().IsNull || !TryGetDragPosition(frame, hwnd, out position)) return false;
        }

        // The default window procedure starts the interactive sizing loop on its next message.
        return PInvoke.PostMessage(hwnd, PInvoke.WM_NCLBUTTONDOWN, (WPARAM)(nuint)hitTest, position);
    }

    private static bool TryGetDragPosition(WindowsFrame frame, HWND hwnd, out LPARAM position)
    {
        position = default;
        if (hwnd.IsNull || frame.Handle != hwnd || frame.IsNativeChild || !frame.Resizable || frame.Fullscreen ||
            PInvoke.GetForegroundWindow() != hwnd || !PInvoke.IsWindowVisible(hwnd) || !PInvoke.IsWindowEnabled(hwnd) ||
            PInvoke.IsIconic(hwnd) || PInvoke.IsZoomed(hwnd)) return false;

        const int excluded = (int)(WINDOW_EX_STYLE.WS_EX_NOACTIVATE | WINDOW_EX_STYLE.WS_EX_TRANSPARENT);
        if ((PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE) & excluded) != 0 ||
            (PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE) & (int)WINDOW_STYLE.WS_THICKFRAME) == 0)
            return false;

        var primary = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_SWAPBUTTON) != 0
            ? VIRTUAL_KEY.VK_RBUTTON
            : VIRTUAL_KEY.VK_LBUTTON;
        if ((PInvoke.GetAsyncKeyState((int)primary) & 0x8000) == 0 ||
            !PInvoke.GetCursorPos(out var screen) || !PInvoke.GetClientRect(hwnd, out var area)) return false;

        var local = screen;
        if (!PInvoke.ScreenToClient(hwnd, ref local) || local.X < area.left || local.X >= area.right ||
            local.Y < area.top || local.Y >= area.bottom) return false;

        HWND underPointer = PInvoke.WindowFromPoint(screen);
        if (underPointer != hwnd && (underPointer.IsNull || !PInvoke.IsChild(hwnd, underPointer))) return false;
        return ReferenceEquals(WindowsHost.Find(frame.Id), frame) && frame.Handle == hwnd &&
            PInvoke.GetForegroundWindow() == hwnd && (PInvoke.GetAsyncKeyState((int)primary) & 0x8000) != 0 &&
            PInvoke.GetCursorPos(out var latest) && latest == screen && TryPackScreenPoint(screen.X, screen.Y, out position);
    }

    internal static uint HitTest(int direction) => direction switch
    {
        1 => PInvoke.HTLEFT,
        2 => PInvoke.HTRIGHT,
        4 => PInvoke.HTTOP,
        5 => PInvoke.HTTOPLEFT,
        6 => PInvoke.HTTOPRIGHT,
        8 => PInvoke.HTBOTTOM,
        9 => PInvoke.HTBOTTOMLEFT,
        10 => PInvoke.HTBOTTOMRIGHT,
        _ => 0
    };

    internal static bool TryPackScreenPoint(int x, int y, out LPARAM position)
    {
        // WM_NCLBUTTONDOWN stores signed 16-bit screen coordinates, including negative monitor origins.
        position = default;
        if (x is < short.MinValue or > short.MaxValue || y is < short.MinValue or > short.MaxValue) return false;
        position = (LPARAM)unchecked((nint)((uint)(ushort)x | ((uint)(ushort)y << 16)));
        return true;
    }
}
