using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed unsafe partial class WindowsFrame // sonda-ignore: cs/unsafe-code -- Win32 reads the frame adjustment rectangle during the call.
{
    private bool fullscreenTransition;

    internal bool SetFullscreenOnMonitor(int x, int y)
    {
        if (Handle.IsNull || fullscreenTransition || shadowTransition) return false;
        var monitor = PInvoke.MonitorFromPoint(new() { X = x, Y = y }, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONULL);
        return ReadMonitor(monitor) is { } bounds && ContainsFullscreenPoint(bounds, x, y) &&
            ChangeFullscreen(bounds);
    }

    private bool SetFullscreen(bool enabled)
    {
        if (fullscreenTransition || shadowTransition) return false;
        if (enabled == Fullscreen) return true;
        if (Handle.IsNull) return false;
        if (!enabled) return ChangeFullscreen(null);
        var monitor = PInvoke.MonitorFromWindow(Handle, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        return ReadMonitor(monitor) is { } bounds && ChangeFullscreen(bounds);
    }

    private static RECT? ReadMonitor(HMONITOR monitor)
    {
        if ((nint)monitor == 0) return null;
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        return PInvoke.GetMonitorInfo(monitor, ref info) ? info.rcMonitor : null;
    }

    internal static bool ContainsFullscreenPoint(RECT bounds, int x, int y) =>
        x >= bounds.left && x < bounds.right && y >= bounds.top && y < bounds.bottom;

    internal static bool TryFullscreenSize(RECT bounds, out int width, out int height)
    {
        long x = (long)bounds.right - bounds.left, y = (long)bounds.bottom - bounds.top;
        if (x is > 0 and <= int.MaxValue && y is > 0 and <= int.MaxValue)
        {
            width = (int)x;
            height = (int)y;
            return true;
        }
        width = height = 0;
        return false;
    }

    private bool ChangeFullscreen(RECT? desired)
    {
        var changed = ChangeFullscreen(desired, CaptureFullscreenFrame, ApplyFullscreenFrame, RestoreFullscreenFrame);
        if (changed)
        {
            RefreshFrameColors();
            WindowsHost.Emit(Id, 15);
        }
        return changed;
    }

    internal readonly record struct FullscreenSnapshot(int Style, WINDOWPLACEMENT Placement, RECT Bounds);

    internal bool ChangeFullscreen(RECT? desired, Func<FullscreenSnapshot?> capture,
        Func<int, RECT, bool> apply, Func<int, WINDOWPLACEMENT, bool> restore)
    {
        if (fullscreenTransition) return false;
        if (desired is null && !Fullscreen) return true;
        if (desired is { } rectangle && !TryFullscreenSize(rectangle, out _, out _)) return false;

        fullscreenTransition = true;
        try
        {
            if (capture() is not { } current) return false;
            var wasFullscreen = Fullscreen;
            if (desired is { } bounds)
            {
                if (wasFullscreen && SameBounds(current.Bounds, bounds) &&
                    current.Placement.showCmd is not (SHOW_WINDOW_CMD.SW_SHOWMINIMIZED or SHOW_WINDOW_CMD.SW_SHOWMAXIMIZED))
                    return true;

                if (!wasFullscreen)
                {
                    savedPlacement = current.Placement;
                    savedStyle = WithoutShowState(current.Style);
                }
                Fullscreen = true;
                int style = (WithoutShowState(current.Style) & ~(int)WINDOW_STYLE.WS_OVERLAPPEDWINDOW) | Popup;
                if (apply(style, bounds)) return true;
            }
            else
            {
                Fullscreen = false;
                if (restore(savedStyle, savedPlacement))
                {
                    savedStyle = 0;
                    savedPlacement = default;
                    return true;
                }
            }

            Fullscreen = wasFullscreen;
            bool restored = restore(WithoutShowState(current.Style), current.Placement);
            if (!wasFullscreen)
            {
                // Keep the original placement available for an explicit exit
                // if Windows refused to finish rolling back the first entry.
                Fullscreen = !restored;
                if (restored)
                {
                    savedStyle = 0;
                    savedPlacement = default;
                }
            }
            return false;
        }
        finally { fullscreenTransition = false; }
    }

    private static int WithoutShowState(int style) => style & ~(int)(WINDOW_STYLE.WS_MINIMIZE | WINDOW_STYLE.WS_MAXIMIZE);

    private static bool SameBounds(RECT left, RECT right) => left.left == right.left && left.top == right.top &&
        left.right == right.right && left.bottom == right.bottom;

    private FullscreenSnapshot? CaptureFullscreenFrame()
    {
        var placement = new WINDOWPLACEMENT { length = (uint)sizeof(WINDOWPLACEMENT) };
        return PInvoke.GetWindowPlacement(Handle, ref placement) && PInvoke.GetWindowRect(Handle, out var bounds)
            ? new(PInvoke.GetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE), placement, bounds) : null;
    }

    private bool ApplyFullscreenFrame(int style, RECT bounds)
    {
        HWND target = Handle;
        if (PInvoke.IsZoomed(target) || PInvoke.IsIconic(target)) PInvoke.ShowWindow(target, SHOW_WINDOW_CMD.SW_RESTORE);
        if (!WriteFullscreenStyle(target, style)) return false;
        ClearMaximizeRegion();
        if (WindowsHost.Find(target) != this) return false;
        ApplyGlassMargins();
        return MoveFullscreenFrame(target, bounds);
    }

    private bool RestoreFullscreenFrame(int style, WINDOWPLACEMENT placement)
    {
        HWND target = Handle;
        if (!WriteFullscreenStyle(target, style)) return false;
        ApplyGlassMargins();
        if (!PInvoke.SetWindowPlacement(target, in placement) || WindowsHost.Find(target) != this ||
            !RefreshDecorations() || WindowsHost.Find(target) != this) return false;
        if (!Fullscreen)
        {
            if (Decorated) ApplyTheme(theme);
            else RefreshMaximizeRegion();
            if (canClose is bool closable) ApplyCloseMenuState(closable);
        }
        return WindowsHost.Find(target) == this;
    }

    private bool WriteFullscreenStyle(HWND target, int style)
    {
        if (target.IsNull || WindowsHost.Find(target) != this) return false;
        const WINDOW_LONG_PTR_INDEX index = WINDOW_LONG_PTR_INDEX.GWL_STYLE;
        PInvoke.SetWindowLong(target, index, style);
        return WindowsHost.Find(target) == this && PInvoke.GetWindowLong(target, index) == style;
    }

    private bool MoveFullscreenFrame(HWND target, RECT bounds) =>
        TryFullscreenSize(bounds, out int width, out int height) &&
        PInvoke.SetWindowPos(target, default, bounds.left, bounds.top, width, height, Reframe) &&
        WindowsHost.Find(target) == this;

    private void UpdateFullscreenMonitor(RECT recommended)
    {
        var monitor = PInvoke.MonitorFromRect(in recommended, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        if (ReadMonitor(monitor) is not { } bounds) return;
        fullscreenTransition = true;
        try { MoveFullscreenFrame(Handle, bounds); }
        finally { fullscreenTransition = false; }
    }
}
