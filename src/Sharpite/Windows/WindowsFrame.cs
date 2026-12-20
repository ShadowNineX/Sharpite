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
    private const SET_WINDOW_POS_FLAGS Reframe = SET_WINDOW_POS_FLAGS.SWP_NOZORDER |
        SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED;
    private readonly bool transparent, borderless;
    private TitleBarTheme theme;
    private int minWidth, minHeight, maxWidth, maxHeight, savedStyle;
    private WindowSizeConstraints? contentSizeLimits;
    private WINDOWPLACEMENT savedPlacement;
    internal int Id { get; }
    internal HWND Handle { get; set; }
    internal bool Fullscreen { get; private set; }
    internal bool Resizable { get; private set; } = true;
    internal HACCEL Accelerators { get; set; }

    internal WindowsFrame(int id, bool transparent, bool borderless, TitleBarTheme theme)
    {
        Id = id;
        this.transparent = transparent;
        this.borderless = borderless;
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
        if (borderless || !Enum.IsDefined(requested)) return false;
        HIGHCONTRASTW contrast = new() { cbSize = (uint)sizeof(HIGHCONTRASTW) };
        bool high = PInvoke.SystemParametersInfo(SYSTEM_PARAMETERS_INFO_ACTION.SPI_GETHIGHCONTRAST, contrast.cbSize, &contrast, 0) && (contrast.dwFlags & HIGHCONTRASTW_FLAGS.HCF_HIGHCONTRASTON) != 0;
        int dark = !high && (requested == TitleBarTheme.Dark || (requested == TitleBarTheme.System && ReadTheme() == 1)) ? 1 : 0;
        if (PInvoke.DwmSetWindowAttribute(Handle, DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE, &dark, sizeof(int)).Value < 0) return false;
        theme = requested;
        return true;
    }

    internal bool Create(string title, int width, int height, bool chromium)
    {
        int dpi = (int)PInvoke.GetDpiForSystem();
        width = PInvoke.MulDiv(width, dpi, 96);
        height = PInvoke.MulDiv(height, dpi, 96);
        WINDOW_STYLE style = borderless ? WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_SYSMENU | WINDOW_STYLE.WS_MINIMIZEBOX | WINDOW_STYLE.WS_MAXIMIZEBOX | WINDOW_STYLE.WS_THICKFRAME : WINDOW_STYLE.WS_OVERLAPPEDWINDOW;
        if (chromium) style |= WINDOW_STYLE.WS_CLIPCHILDREN;
        fixed (char* cls = "SharpiteWindow", caption = title)
            Handle = PInvoke.CreateWindowEx(0, cls, caption, style, PInvoke.CW_USEDEFAULT, PInvoke.CW_USEDEFAULT, width, height, default, default, (HINSTANCE)PInvoke.GetModuleHandle((PCWSTR)default), (void*)(nint)Id);
        if ((nint)Handle == 0) return false;
        if (WindowsIcons.Large != 0) PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, (WPARAM)(nuint)1, (LPARAM)WindowsIcons.Large);
        if (WindowsIcons.Small != 0) PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, (WPARAM)(nuint)0, (LPARAM)WindowsIcons.Small);
        if (borderless)
        {
            MONITORINFO m = new() { cbSize = (uint)sizeof(MONITORINFO) };
            if (PInvoke.GetMonitorInfo(PInvoke.MonitorFromWindow(Handle, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY), ref m))
                PInvoke.SetWindowPos(Handle, default, m.rcWork.left + Math.Max(0, (m.rcWork.right - m.rcWork.left - width) / 2), m.rcWork.top + Math.Max(0, (m.rcWork.bottom - m.rcWork.top - height) / 2), width, height, Reframe);
        }
        if (transparent)
        {
            if (!borderless) { MARGINS margins = new() { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 }; PInvoke.DwmExtendFrameIntoClientArea(Handle, &margins); }
            HRGN region = PInvoke.CreateRectRgn(0, 0, -1, -1);
            if ((nint)region == 0) { PInvoke.DestroyWindow(Handle); return false; }
            DWM_BLURBEHIND blur = new() { dwFlags = 3, fEnable = true, hRgnBlur = region };
            var result = PInvoke.DwmEnableBlurBehindWindow(Handle, &blur);
            PInvoke.DeleteObject((HGDIOBJ)region);
            if (result.Value < 0) { PInvoke.DestroyWindow(Handle); return false; }
        }
        if (!borderless) ApplyTheme(theme);
        PInvoke.ShowWindow(Handle, SHOW_WINDOW_CMD.SW_SHOW);
        return true;
    }

    internal bool Control(WindowControl command, int a, int b)
    {
        const int frameMask = (int)(WINDOW_STYLE.WS_THICKFRAME | WINDOW_STYLE.WS_MAXIMIZEBOX);
        const SET_WINDOW_POS_FLAGS refresh = Reframe | SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE;
        switch (command)
        {
            case WindowControl.MinSize: minWidth = a; minHeight = b; return true;
            case WindowControl.MaxSize: maxWidth = a; maxHeight = b; return true;
            case WindowControl.Resizable:
                Resizable = a != 0;
                if (Fullscreen) savedStyle = Resizable ? savedStyle | frameMask : savedStyle & ~frameMask;
                else
                {
                    int style = PInvoke.GetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
                    PInvoke.SetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE, Resizable ? style | frameMask : style & ~frameMask);
                    PInvoke.SetWindowPos(Handle, default, 0, 0, 0, 0, refresh);
                }
                WindowsHost.Emit(Id, 15);
                return true;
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
                    PInvoke.SetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE, (savedStyle & ~(int)WINDOW_STYLE.WS_OVERLAPPEDWINDOW) | unchecked((int)WINDOW_STYLE.WS_POPUP));
                    PInvoke.SetWindowPos(Handle, default, m.rcMonitor.left, m.rcMonitor.top, m.rcMonitor.right - m.rcMonitor.left, m.rcMonitor.bottom - m.rcMonitor.top, Reframe);
                }
                else
                {
                    Fullscreen = false;
                    PInvoke.SetWindowLong(Handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE, savedStyle);
                    PInvoke.SetWindowPlacement(Handle, in savedPlacement);
                    PInvoke.SetWindowPos(Handle, default, 0, 0, 0, 0, refresh);
                }
                WindowsHost.Emit(Id, 15);
                return true;
            default: return false;
        }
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

    private bool ResizeFrame(int dpi, int width, int height)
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
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
    }

    private bool TryInsets(int dpi, out int horizontal, out int vertical)
    {
        horizontal = vertical = 0;
        if (borderless) return true;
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
        if ((msg == PInvoke.WM_SETTINGCHANGE || msg == PInvoke.WM_THEMECHANGED) && !borderless) ApplyTheme(theme);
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
        if (msg == PInvoke.WM_NCHITTEST && borderless && Resizable && !Fullscreen && !PInvoke.IsZoomed(Handle) && PInvoke.GetWindowRect(Handle, out var bounds))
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
        if (msg == PInvoke.WM_NCCALCSIZE && borderless && (nuint)wp != 0)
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
