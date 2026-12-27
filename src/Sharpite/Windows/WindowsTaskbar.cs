using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows6.1")]
// Taskbar COM and GDI pointers are local to the UI call and released in finally blocks.
internal static unsafe class WindowsTaskbar // sonda-ignore: cs/unsafe-code
{
    internal static bool SetTabVisible(HWND hwnd, bool visible)
    {
        ITaskbarList3* taskbar = null;
        try
        {
            if (TaskbarList.CreateInstance(out taskbar).Failed || taskbar == null) return false;
            taskbar->HrInit();
            if (visible) taskbar->AddTab(hwnd);
            else taskbar->DeleteTab(hwnd);
            return true;
        }
        catch (COMException) { return false; }
        finally { if (taskbar != null) taskbar->Release(); }
    }

    [SupportedOSPlatform("windows10.0")]
    internal static bool SetOverlayIcon(nint handle, string? absoluteIcoPath)
    {
        if (handle == 0) return false;
        HICON large = default, small = default;
        if (absoluteIcoPath is not null && !WindowsIcons.TryLoadFile(absoluteIcoPath, out large, out small)) return false;

        ITaskbarList3* taskbar = null;
        try
        {
            if (TaskbarList.CreateInstance(out taskbar).Failed || taskbar == null) return false;
            taskbar->HrInit();
            taskbar->SetOverlayIcon((HWND)handle, small, (PCWSTR)default);
            return true;
        }
        catch (COMException) { return false; }
        finally
        {
            if (taskbar != null) taskbar->Release();
            // The shell copies the supplied icon before returning.
            if ((nint)small != 0) PInvoke.DestroyIcon(small);
            if ((nint)large != 0) PInvoke.DestroyIcon(large);
        }
    }

    internal static bool RequestUserAttention(nint handle, WindowAttention? attention)
    {
        if (handle == 0) return false;
        HWND hwnd = (HWND)handle;
        bool focused = attention is not null && hwnd == PInvoke.GetForegroundWindow() && !PInvoke.IsIconic(hwnd);
        if (CreateAttentionFlash(hwnd, attention, focused) is FLASHWINFO flash)
        {
            // The return value describes the prior caption state.
            PInvoke.FlashWindowEx(&flash);
        }
        return true;
    }

    internal static FLASHWINFO? CreateAttentionFlash(HWND hwnd, WindowAttention? attention, bool focused)
    {
        if (focused && attention is not null) return null;
        var (flags, count) = attention switch
        {
            null => (FLASHWINFO_FLAGS.FLASHW_STOP, 0u),
            WindowAttention.Critical => (FLASHWINFO_FLAGS.FLASHW_ALL | FLASHWINFO_FLAGS.FLASHW_TIMERNOFG, uint.MaxValue),
            WindowAttention.Informational => (FLASHWINFO_FLAGS.FLASHW_TRAY, 4u),
            _ => throw new ArgumentOutOfRangeException(nameof(attention))
        };
        return new FLASHWINFO { cbSize = (uint)sizeof(FLASHWINFO), hwnd = hwnd, dwFlags = flags, uCount = count };
    }

    internal static bool Apply(nint handle, Feature feature, int value, string text)
    {
        if (handle == 0) return false;
        HWND hwnd = (HWND)handle;
        if (feature == Feature.Flash)
        {
            FLASHWINFO flash = new()
            {
                cbSize = (uint)sizeof(FLASHWINFO),
                hwnd = hwnd,
                dwFlags = value != 0 ? FLASHWINFO_FLAGS.FLASHW_TRAY | FLASHWINFO_FLAGS.FLASHW_TIMERNOFG : FLASHWINFO_FLAGS.FLASHW_STOP
            };
            PInvoke.FlashWindowEx(&flash);
            return true;
        }
        if (feature == Feature.Backdrop)
        {
            int backdrop = value == 0 ? 1 : value == 2 ? 2 : 3;
            return PInvoke.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_SYSTEMBACKDROP_TYPE, &backdrop, sizeof(int)).Succeeded;
        }
        ITaskbarList3* taskbar = null;
        try
        {
            if (TaskbarList.CreateInstance(out taskbar).Value < 0 || taskbar == null) return false;
            taskbar->HrInit();
            if (feature == Feature.Badge) return Badge(taskbar, hwnd, text);
            TBPFLAG state = feature switch
            {
                Feature.ProgressPaused => TBPFLAG.TBPF_PAUSED,
                Feature.ProgressError => TBPFLAG.TBPF_ERROR,
                _ when value == -1 => TBPFLAG.TBPF_NOPROGRESS,
                _ when value == -2 => TBPFLAG.TBPF_INDETERMINATE,
                _ => TBPFLAG.TBPF_NORMAL
            };
            if (value >= 0) taskbar->SetProgressValue(hwnd, (ulong)value, 100);
            taskbar->SetProgressState(hwnd, state);
            return true;
        }
        catch (COMException) { return false; }
        finally { if (taskbar != null) taskbar->Release(); }
    }

    private static bool Badge(ITaskbarList3* taskbar, HWND hwnd, string text)
    {
        if (text.Length == 0)
        {
            taskbar->SetOverlayIcon(hwnd, (HICON)default, (PCWSTR)default);
            return true;
        }
        HDC screen = PInvoke.GetDC(default), dc = default;
        HBITMAP bitmap = default, mask = default;
        HBRUSH brush = default;
        HICON icon = default;
        HGDIOBJ previous = default;
        try
        {
            if ((nint)screen == 0) return false;
            dc = PInvoke.CreateCompatibleDC(screen);
            bitmap = PInvoke.CreateCompatibleBitmap(screen, 32, 32);
            mask = PInvoke.CreateBitmap(32, 32, 1, 1, null);
            brush = PInvoke.CreateSolidBrush((COLORREF)0x002d23cd);
            if ((nint)dc == 0 || (nint)bitmap == 0 || (nint)mask == 0 || (nint)brush == 0) return false;
            previous = PInvoke.SelectObject(dc, bitmap);
            if ((nint)previous == 0 || (nint)previous == -1) return false;
            RECT rect = new() { right = 32, bottom = 32 };
            if (PInvoke.FillRect(dc, &rect, brush) == 0) return false;
            PInvoke.SetBkMode(dc, BACKGROUND_MODE.TRANSPARENT);
            PInvoke.SetTextColor(dc, (COLORREF)0x00ffffff);
            fixed (char* label = text)
            {
                PInvoke.DrawText(dc, label, -1, &rect, DRAW_TEXT_FORMAT.DT_CENTER | DRAW_TEXT_FORMAT.DT_VCENTER |
                    DRAW_TEXT_FORMAT.DT_SINGLELINE | DRAW_TEXT_FORMAT.DT_END_ELLIPSIS | DRAW_TEXT_FORMAT.DT_NOPREFIX);
                PInvoke.SelectObject(dc, previous);
                previous = default;
                ICONINFO info = new() { fIcon = true, hbmColor = bitmap, hbmMask = mask };
                icon = PInvoke.CreateIconIndirect(&info);
                if ((nint)icon == 0) return false;
                taskbar->SetOverlayIcon(hwnd, icon, label);
            }
            return true;
        }
        finally
        {
            if ((nint)icon != 0) PInvoke.DestroyIcon(icon);
            if ((nint)previous != 0 && (nint)previous != -1) PInvoke.SelectObject(dc, previous);
            if ((nint)brush != 0) PInvoke.DeleteObject(brush);
            if ((nint)bitmap != 0) PInvoke.DeleteObject(bitmap);
            if ((nint)mask != 0) PInvoke.DeleteObject(mask);
            if ((nint)dc != 0) PInvoke.DeleteDC(dc);
            if ((nint)screen != 0) PInvoke.ReleaseDC(default, screen);
        }
    }
}
