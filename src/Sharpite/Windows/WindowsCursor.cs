using System.Drawing;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static class WindowsCursor
{
    internal static bool TryGetPosition(out double x, out double y)
    {
        bool available = PInvoke.GetCursorPos(out var point);
        x = available ? point.X : 0;
        y = available ? point.Y : 0;
        return available;
    }

    internal static bool Move(int id, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 ||
            WindowsHost.Find(id) is not { } frame || frame.Handle.IsNull) return false;

        HWND hwnd = frame.Handle;
        if (!BelongsTo(hwnd, PInvoke.GetForegroundWindow()) ||
            !PInvoke.IsWindowVisible(hwnd) || !PInvoke.IsWindowEnabled(hwnd) || PInvoke.IsIconic(hwnd) ||
            !PInvoke.GetClientRect(hwnd, out var client)) return false;

        uint dpi = PInvoke.GetDpiForWindow(hwnd);
        if (dpi == 0) return false;
        double pixelX = x * (dpi / 96d);
        double pixelY = y * (dpi / 96d);
        if (pixelX >= client.right || pixelY >= client.bottom) return false;
        Point target = new((int)pixelX, (int)pixelY);
        if (!PInvoke.ClientToScreen(hwnd, ref target) ||
            !BelongsTo(hwnd, PInvoke.WindowFromPoint(target)) ||
            !PInvoke.GetClipCursor(out var clip) || !Contains(clip, target)) return false;

        // The shared cursor must already be in this frame's unobscured client area.
        if (!PInvoke.GetCursorPos(out var current)) return false;
        Point local = current;
        if (!PInvoke.ScreenToClient(hwnd, ref local) || !Contains(client, local) ||
            !BelongsTo(hwnd, PInvoke.WindowFromPoint(current))) return false;

        if (!ReferenceEquals(WindowsHost.Find(id), frame) || frame.Handle != hwnd ||
            !BelongsTo(hwnd, PInvoke.GetForegroundWindow()) ||
            !PInvoke.GetCursorPos(out var latest) || latest.X != current.X || latest.Y != current.Y) return false;

        // A clip change or concurrent input can still affect native readback.
        return PInvoke.SetCursorPos(target.X, target.Y) &&
            PInvoke.GetCursorPos(out var actual) && actual.X == target.X && actual.Y == target.Y;
    }

    private static bool Contains(RECT rect, Point point) =>
        point.X >= rect.left && point.Y >= rect.top && point.X < rect.right && point.Y < rect.bottom;

    private static bool BelongsTo(HWND frame, HWND candidate) =>
        candidate == frame || (!candidate.IsNull && PInvoke.IsChild(frame, candidate));
}
