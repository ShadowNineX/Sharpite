using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.Registry;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.Controls;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed unsafe partial class WindowsFrame // sonda-ignore: cs/unsafe-code -- Win32 message payloads and APIs use native pointers.
{
    [LibraryImport("user32.dll", EntryPoint = "GetWindow")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial nint GetOwnedWindow(nint hwnd, uint command);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial nint SetWindowOwner64(nint hwnd, int index, nint value);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial int SetWindowOwner32(nint hwnd, int index, int value);
    private const SET_WINDOW_POS_FLAGS Reframe = SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
        SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED;
    private const SET_WINDOW_POS_FLAGS RefreshFrame = Reframe | SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
        SET_WINDOW_POS_FLAGS.SWP_NOSIZE;
    private const int Caption = (int)WINDOW_STYLE.WS_CAPTION;
    private const int Popup = unchecked((int)WINDOW_STYLE.WS_POPUP);
    private readonly bool transparent;
    private bool ignoringCursor;
    private bool? taskbarVisible;
    private bool taskbarTabAdded, changingTaskbar, taskbarRefreshQueued;
    private TitleBarTheme theme;
    private int minWidth, minHeight, maxWidth, maxHeight, savedStyle;
    private WindowSizeConstraints? contentSizeLimits;
    private WINDOWPLACEMENT savedPlacement;
    internal int Id { get; }
    internal HWND Handle { get; set; }
    internal bool Decorated { get; private set; }
    internal bool Fullscreen { get; private set; }
    internal bool Resizable { get; private set; } = true;
    internal HACCEL Accelerators { get; set; }

    internal WindowsFrame(int id, bool transparent, bool borderless, TitleBarTheme theme)
    {
        Id = id;
        this.transparent = transparent;
        Decorated = !borderless;
        this.theme = theme;
    }

    internal static int ReadTheme()
    {
        uint value = 1, size = sizeof(uint);
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        const string name = "AppsUseLightTheme";
        fixed (char* subkey = path, valueName = name)
        {
            var result = PInvoke.RegGetValue(HKEY.HKEY_CURRENT_USER, subkey, valueName,
                REG_ROUTINE_FLAGS.RRF_RT_REG_DWORD, null, &value, &size);
            return result == 0 ? (value == 0 ? 1 : 0) : -1;
        }
    }

    internal bool ApplyTheme(TitleBarTheme requested)
    {
        if (!Decorated || !Enum.IsDefined(requested)) return false;
        HIGHCONTRASTW contrast = new() { cbSize = (uint)sizeof(HIGHCONTRASTW) };
        bool high = PInvoke.SystemParametersInfo(SYSTEM_PARAMETERS_INFO_ACTION.SPI_GETHIGHCONTRAST, contrast.cbSize, &contrast, 0) && (contrast.dwFlags & HIGHCONTRASTW_FLAGS.HCF_HIGHCONTRASTON) != 0;
        int dark = !high && (requested == TitleBarTheme.Dark || (requested == TitleBarTheme.System && ReadTheme() == 1)) ? 1 : 0;
        if (PInvoke.DwmSetWindowAttribute(Handle, DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE, &dark, sizeof(int)).Value < 0) return false;
        theme = requested;
        return true;
    }

    internal bool Create(string title, int width, int height, bool chromium, HWND owner = default)
    {
        int dpi = (int)PInvoke.GetDpiForSystem();
        width = PInvoke.MulDiv(width, dpi, 96);
        height = PInvoke.MulDiv(height, dpi, 96);
        var style = (WINDOW_STYLE)DecorationStyle((int)WINDOW_STYLE.WS_OVERLAPPEDWINDOW, Decorated);
        if (chromium) style |= WINDOW_STYLE.WS_CLIPCHILDREN;
        fixed (char* cls = "SharpiteWindow", caption = title)
            Handle = PInvoke.CreateWindowEx(0, cls, caption, style, PInvoke.CW_USEDEFAULT, PInvoke.CW_USEDEFAULT, width, height, owner, default, (HINSTANCE)PInvoke.GetModuleHandle((PCWSTR)default), (void*)(nint)Id);
        if ((nint)Handle == 0) return false;
        if (WindowsIcons.Large != 0) PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, (WPARAM)(nuint)1, (LPARAM)WindowsIcons.Large);
        if (WindowsIcons.Small != 0) PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, (WPARAM)(nuint)0, (LPARAM)WindowsIcons.Small);
        if (!Decorated)
        {
            MONITORINFO m = new() { cbSize = (uint)sizeof(MONITORINFO) };
            if (PInvoke.GetMonitorInfo(PInvoke.MonitorFromWindow(Handle, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY), ref m))
                PInvoke.SetWindowPos(Handle, default, m.rcWork.left + Math.Max(0, (m.rcWork.right - m.rcWork.left - width) / 2), m.rcWork.top + Math.Max(0, (m.rcWork.bottom - m.rcWork.top - height) / 2), width, height, Reframe);
        }
        if (transparent)
        {
            ApplyGlassMargins();
            HRGN region = PInvoke.CreateRectRgn(0, 0, -1, -1);
            if ((nint)region == 0) { PInvoke.DestroyWindow(Handle); return false; }
            DWM_BLURBEHIND blur = new() { dwFlags = 3, fEnable = true, hRgnBlur = region };
            var result = PInvoke.DwmEnableBlurBehindWindow(Handle, &blur);
            PInvoke.DeleteObject((HGDIOBJ)region);
            if (result.Value < 0) { PInvoke.DestroyWindow(Handle); return false; }
        }
        if (Decorated) ApplyTheme(theme);
        PInvoke.ShowWindow(Handle, SHOW_WINDOW_CMD.SW_SHOW);
        return true;
    }

    internal bool HasOwner(HWND owner) => !Handle.IsNull && GetOwnedWindow((nint)Handle, 4) == (nint)owner;

    internal bool SetTaskbarVisible(bool visible)
    {
        if (Handle.IsNull || changingTaskbar) return false;
        bool shown = PInvoke.IsWindowVisible(Handle);
        if (!shown && !taskbarTabAdded)
        {
            taskbarVisible = visible;
            return true;
        }
        // Shell COM can dispatch sent messages. No lock is held across the call.
        changingTaskbar = true;
        try
        {
            bool add = shown && visible;
            if (!WindowsTaskbar.SetTabVisible(Handle, add)) return false;
            if (WindowsHost.Find(Handle) != this) return false;
            taskbarTabAdded = add;
            taskbarVisible = visible;
            if (shown != PInvoke.IsWindowVisible(Handle)) QueueTaskbarRefresh();
            return true;
        }
        finally { changingTaskbar = false; }
    }

    internal void QueueTaskbarRefresh(bool suppressOnly = false)
    {
        if (taskbarVisible is null || (suppressOnly && taskbarVisible == true) || taskbarRefreshQueued) return;
        taskbarRefreshQueued = PInvoke.PostMessage(Handle, WindowsHost.RefreshTaskbarTab, default, default);
    }

    internal void RefreshTaskbarVisibility()
    {
        taskbarRefreshQueued = false;
        if (taskbarVisible is bool visible) SetTaskbarVisible(visible);
    }

    internal void ReleaseTaskbarTab()
    {
        if (!taskbarTabAdded) return;
        taskbarTabAdded = false;
        WindowsTaskbar.SetTabVisible(Handle, false);
    }

    internal bool SetIgnoreCursorEvents(bool ignore)
    {
        if (Handle.IsNull) return false;
        if (ignoringCursor == ignore) return true;
        // A layered, transparent top-level HWND passes hit testing through the
        // entire window, including browser child windows on other UI threads.
        const int flags = (int)(WINDOW_EX_STYLE.WS_EX_LAYERED | WINDOW_EX_STYLE.WS_EX_TRANSPARENT);
        const WINDOW_LONG_PTR_INDEX index = WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE;
        int style = PInvoke.GetWindowLong(Handle, index);
        if (ignore && (style & flags) != 0) return false;
        int next = ignore ? style | flags : style & ~flags;
        PInvoke.SetWindowLong(Handle, index, next);
        if (PInvoke.GetWindowLong(Handle, index) != next ||
            (ignore && !PInvoke.SetLayeredWindowAttributes(Handle, default, 255, LAYERED_WINDOW_ATTRIBUTES_FLAGS.LWA_ALPHA)))
        {
            PInvoke.SetWindowLong(Handle, index, style);
            return false;
        }
        ignoringCursor = ignore;
        return true;
    }

    internal bool SetFocusable(bool focusable)
    {
        if (Handle.IsNull) return false;
        const int noActivate = 0x08000000; // WS_EX_NOACTIVATE
        int style = PInvoke.GetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        int next = focusable ? style & ~noActivate : style | noActivate;
        if (next != style) PInvoke.SetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, next);
        return (PInvoke.GetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE) & noActivate) == (next & noActivate);
    }

    internal bool DetachOwner()
    {
        if (Handle.IsNull) return false;
        if (GetOwnedWindow((nint)Handle, 4) == 0) return true;
        Marshal.SetLastPInvokeError(0);
        var previous = IntPtr.Size == 8 ? SetWindowOwner64((nint)Handle, -8, 0) : SetWindowOwner32((nint)Handle, -8, 0);
        return (previous != 0 || Marshal.GetLastPInvokeError() == 0) && GetOwnedWindow((nint)Handle, 4) == 0;
    }

    internal bool Control(WindowControl command, int a, int b)
    {
        const int frameMask = (int)(WINDOW_STYLE.WS_THICKFRAME | WINDOW_STYLE.WS_MAXIMIZEBOX);
        switch (command)
        {
            case WindowControl.MinSize: minWidth = a; minHeight = b; return true;
            case WindowControl.MaxSize: maxWidth = a; maxHeight = b; return true;
            case WindowControl.Resizable:
                Resizable = a != 0;
                if (Fullscreen)
                    savedStyle = ApplyCaptionButtonPreferences(Resizable ? savedStyle | frameMask : savedStyle & ~frameMask);
                else
                {
                    int style = PInvoke.GetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
                    PInvoke.SetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE,
                        ApplyCaptionButtonPreferences(Resizable ? style | frameMask : style & ~frameMask));
                    PInvoke.SetWindowPos(Handle, default, 0, 0, 0, 0, RefreshFrame);
                }
                WindowsHost.Emit(Id, 15);
                return true;
            case WindowControl.Decorations:
                return (a is 0 or 1) && SetDecorations(a == 1);
            case WindowControl.Fullscreen:
                if ((a != 0) == Fullscreen) return true;
                if (a != 0)
                {
                    savedPlacement = new() { length = (uint)sizeof(WINDOWPLACEMENT) };
                    MONITORINFO m = new() { cbSize = (uint)sizeof(MONITORINFO) };
                    if (!PInvoke.GetWindowPlacement(Handle, ref savedPlacement) || !PInvoke.GetMonitorInfo(PInvoke.MonitorFromWindow(Handle, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST), ref m)) return false;
                    if (PInvoke.IsZoomed(Handle) || PInvoke.IsIconic(Handle)) PInvoke.ShowWindow(Handle, SHOW_WINDOW_CMD.SW_RESTORE);
                    savedStyle = PInvoke.GetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
                    Fullscreen = true;
                    ClearMaximizeRegion();
                    PInvoke.SetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE, (savedStyle & ~(int)WINDOW_STYLE.WS_OVERLAPPEDWINDOW) | Popup);
                    ApplyGlassMargins();
                    PInvoke.SetWindowPos(Handle, default, m.rcMonitor.left, m.rcMonitor.top, m.rcMonitor.right - m.rcMonitor.left, m.rcMonitor.bottom - m.rcMonitor.top, Reframe);
                }
                else
                {
                    Fullscreen = false;
                    PInvoke.SetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE, savedStyle);
                    PInvoke.SetWindowPlacement(Handle, in savedPlacement);
                    ApplyGlassMargins();
                    RefreshDecorations();
                    if (Decorated) ApplyTheme(theme);
                    else RefreshMaximizeRegion();
                    if (canClose is bool closable) ApplyCloseMenuState(closable);
                }
                WindowsHost.Emit(Id, 15);
                return true;
            default: return false;
        }
    }

    private static int DecorationStyle(int style, bool decorated) =>
        (style & ~(Caption | Popup)) | (decorated ? Caption : Popup);

    private bool SetDecorations(bool decorated)
    {
        if (Handle.IsNull) return false;
        if (Decorated == decorated) return true;
        if (Fullscreen)
        {
            savedStyle = DecorationStyle(savedStyle, decorated);
            Decorated = decorated;
            if (decorated) maximizeRegion = default;
        }
        else
        {
            int previous = PInvoke.GetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
            Decorated = decorated;
            if (PInvoke.SetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE, DecorationStyle(previous, decorated)) == 0 &&
                Marshal.GetLastPInvokeError() != 0)
            {
                Decorated = !decorated;
                return false;
            }
            ApplyGlassMargins();
            if (!RefreshDecorations())
            {
                Decorated = !decorated;
                PInvoke.SetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE, previous);
                ApplyGlassMargins();
                RefreshDecorations();
                return false;
            }
            if (decorated)
            {
                maximizeRegion = default;
                ClearMaximizeRegion();
                ApplyTheme(theme);
            }
        }
        WindowsHost.Emit(Id, 15);
        return true;
    }

    private void ApplyGlassMargins()
    {
        if (!transparent) return;
        int margin = Decorated && !Fullscreen ? -1 : 0;
        MARGINS margins = new() { cxLeftWidth = margin, cxRightWidth = margin, cyTopHeight = margin, cyBottomHeight = margin };
        PInvoke.DwmExtendFrameIntoClientArea(Handle, &margins);
    }

    private bool RefreshDecorations()
    {
        if (Fullscreen || contentSizeLimits is not { } limits || limits == default ||
            PInvoke.IsZoomed(Handle) || PInvoke.IsIconic(Handle))
            return PInvoke.SetWindowPos(Handle, default, 0, 0, 0, 0, RefreshFrame);

        return PInvoke.GetWindowRect(Handle, out var rect) &&
            ResizeFrame((int)PInvoke.GetDpiForWindow(Handle), rect.right - rect.left, rect.bottom - rect.top,
                SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
    }

    internal bool SetSizeConstraints(WindowSizeConstraints limits)
    {
        var previous = contentSizeLimits;
        contentSizeLimits = limits;
        if (limits != default && !Fullscreen && !PInvoke.IsZoomed(Handle) && !PInvoke.IsIconic(Handle))
        {
            if (!PInvoke.GetWindowRect(Handle, out var rect) ||
                !ResizeFrame((int)PInvoke.GetDpiForWindow(Handle), rect.right - rect.left, rect.bottom - rect.top))
            {
                contentSizeLimits = previous;
                return false;
            }
        }
        return true;
    }

    internal bool Resize(int width, int height)
    {
        int dpi = (int)PInvoke.GetDpiForWindow(Handle);
        return ResizeFrame(dpi, PInvoke.MulDiv(width, dpi, 96), PInvoke.MulDiv(height, dpi, 96));
    }

    private bool ResizeFrame(int dpi, int width, int height, SET_WINDOW_POS_FLAGS flags = 0)
    {
        if (dpi == 0 || width <= 0 || height <= 0) return false;
        if (!Fullscreen && contentSizeLimits is { } limits && limits != default)
        {
            if (!TryInsets(dpi, out int horizontal, out int vertical)) return false;
            width = Math.Clamp(width, FrameSize(limits.MinWidth, dpi, horizontal) ?? 1,
                FrameSize(limits.MaxWidth, dpi, horizontal) ?? int.MaxValue);
            height = Math.Clamp(height, FrameSize(limits.MinHeight, dpi, vertical) ?? 1,
                FrameSize(limits.MaxHeight, dpi, vertical) ?? int.MaxValue);
        }
        return PInvoke.SetWindowPos(Handle, default, 0, 0, width, height,
            flags | SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
    }

    private bool TryInsets(int dpi, out int horizontal, out int vertical)
    {
        horizontal = vertical = 0;
        if (!Decorated || Fullscreen) return true;
        RECT rect = default;
        var style = (WINDOW_STYLE)PInvoke.GetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
        var extended = (WINDOW_EX_STYLE)PInvoke.GetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        if (!PInvoke.AdjustWindowRectExForDpi(ref rect, style, PInvoke.GetMenu(Handle) != default, extended, (uint)dpi))
            return false;
        horizontal = rect.right - rect.left;
        vertical = rect.bottom - rect.top;
        return true;
    }

    private static int? FrameSize(int? logical, int dpi, int inset) => logical is { } size
        ? (int)Math.Min(int.MaxValue, ((long)size * dpi + 48) / 96 + inset) : null;

    internal LRESULT? HandleMessage(uint msg, WPARAM wp, LPARAM lp)
    {
        if (msg == PInvoke.WM_WINDOWPOSCHANGING && (nint)lp != 0) KeepWindowAtBottom(ref *(WINDOWPOS*)(nint)lp);
        if (msg == PInvoke.WM_SYSCOMMAND && BlocksCaptionCommand((uint)(nuint)wp)) return (LRESULT)0;
        if ((msg == PInvoke.WM_SETTINGCHANGE || msg == PInvoke.WM_THEMECHANGED) && Decorated) ApplyTheme(theme);
        if (msg == PInvoke.WM_DPICHANGED)
        {
            RECT r = *(RECT*)(nint)lp;
            PInvoke.SetWindowPos(Handle, default, r.left, r.top, r.right - r.left, r.bottom - r.top, SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
            return (LRESULT)0;
        }
        if (msg == PInvoke.WM_GETMINMAXINFO && !Fullscreen)
        {
            var m = (MINMAXINFO*)(nint)lp;
            int dpi = (int)PInvoke.GetDpiForWindow(Handle);
            if (contentSizeLimits is { } limits)
            {
                if (limits != default && dpi > 0 && TryInsets(dpi, out int horizontal, out int vertical))
                {
                    m->ptMinTrackSize.X = Math.Max(m->ptMinTrackSize.X, FrameSize(limits.MinWidth, dpi, horizontal) ?? 0);
                    m->ptMinTrackSize.Y = Math.Max(m->ptMinTrackSize.Y, FrameSize(limits.MinHeight, dpi, vertical) ?? 0);
                    m->ptMaxTrackSize.X = Math.Max(m->ptMinTrackSize.X, FrameSize(limits.MaxWidth, dpi, horizontal) ?? m->ptMaxTrackSize.X);
                    m->ptMaxTrackSize.Y = Math.Max(m->ptMinTrackSize.Y, FrameSize(limits.MaxHeight, dpi, vertical) ?? m->ptMaxTrackSize.Y);
                }
                return (LRESULT)0;
            }
            if (minWidth != 0) m->ptMinTrackSize.X = PInvoke.MulDiv(minWidth, dpi, 96);
            if (minHeight != 0) m->ptMinTrackSize.Y = PInvoke.MulDiv(minHeight, dpi, 96);
            if (maxWidth != 0) m->ptMaxTrackSize.X = PInvoke.MulDiv(maxWidth, dpi, 96);
            if (maxHeight != 0) m->ptMaxTrackSize.Y = PInvoke.MulDiv(maxHeight, dpi, 96);
            return (LRESULT)0;
        }
        if (msg == PInvoke.WM_NCHITTEST && !Decorated && Resizable && !Fullscreen && !PInvoke.IsZoomed(Handle) && PInvoke.GetWindowRect(Handle, out var bounds))
        {
            int x = unchecked((short)(long)(nint)lp), y = unchecked((short)((long)(nint)lp >> 16));
            int edge = PInvoke.MulDiv(6, (int)PInvoke.GetDpiForWindow(Handle), 96);
            bool left = x < bounds.left + edge, right = x >= bounds.right - edge;
            if (y < bounds.top + edge)
                return (LRESULT)(nint)(left ? PInvoke.HTTOPLEFT : right ? PInvoke.HTTOPRIGHT : PInvoke.HTTOP);
            if (y >= bounds.bottom - edge)
                return (LRESULT)(nint)(left ? PInvoke.HTBOTTOMLEFT : right ? PInvoke.HTBOTTOMRIGHT : PInvoke.HTBOTTOM);
            return (LRESULT)(nint)(left ? PInvoke.HTLEFT : right ? PInvoke.HTRIGHT : PInvoke.HTCLIENT);
        }
        if (msg == PInvoke.WM_ERASEBKGND && transparent)
        {
            if (PInvoke.GetClientRect(Handle, out var area)) PInvoke.FillRect((HDC)(nint)(nuint)wp, &area, (HBRUSH)(nint)PInvoke.GetStockObject(GET_STOCK_OBJECT_FLAGS.BLACK_BRUSH));
            return (LRESULT)1;
        }
        if (msg == PInvoke.WM_NCCALCSIZE && (!Decorated || Fullscreen) && (nuint)wp != 0)
        {
            if (PInvoke.IsZoomed(Handle) && !Fullscreen)
            {
                MONITORINFO m = new() { cbSize = (uint)sizeof(MONITORINFO) };
                if (PInvoke.GetMonitorInfo(PInvoke.MonitorFromWindow(Handle, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST), ref m)) *(RECT*)(nint)lp = m.rcWork;
            }
            return (LRESULT)0;
        }
        return null;
    }
}
