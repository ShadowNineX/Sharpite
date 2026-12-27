using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed partial class WindowsFrame
{
    private const uint MinimizeCommand = 0xf020;
    private const uint MaximizeCommand = 0xf030;
    private const uint CloseCommand = 0xf060;
    private const uint GrayedMenuItem = 1;
    private bool? canMinimize, canMaximize, canClose;
    private bool changingCaptionButton;

    [LibraryImport("user32.dll", EntryPoint = "GetSystemMenu")]
    private static partial nint GetWindowSystemMenu(nint window, int revert);

    [LibraryImport("user32.dll", EntryPoint = "EnableMenuItem")]
    private static partial uint UpdateMenuItemState(nint menu, uint command, uint flags);

    internal bool IsMinimizable => canMinimize ?? true;
    internal bool IsMaximizable => canMaximize ?? Resizable;
    internal bool IsClosable => canClose ?? true;

    internal bool SetMinimizable(bool enabled) =>
        SetCaptionButton(ref canMinimize, WINDOW_STYLE.WS_MINIMIZEBOX, enabled);

    internal bool SetMaximizable(bool enabled)
    {
        if (!SetCaptionButton(ref canMaximize, WINDOW_STYLE.WS_MAXIMIZEBOX, enabled)) return false;
        if (enabled) RefreshMaximizeRegion();
        else ClearMaximizeRegion();
        return true;
    }

    internal bool SetClosable(bool enabled)
    {
        if (Handle.IsNull || changingCaptionButton) return false;
        if (Fullscreen)
        {
            canClose = enabled;
            return true;
        }
        bool? previous = canClose;
        canClose = enabled;
        changingCaptionButton = true;
        try
        {
            if (ApplyCloseMenuState(enabled)) return true;
            canClose = previous;
            return false;
        }
        finally { changingCaptionButton = false; }
    }

    private bool ApplyCloseMenuState(bool enabled)
    {
        HWND target = Handle;
        nint menu = GetWindowSystemMenu((nint)target, 0);
        if (menu == 0 || UpdateMenuItemState(menu, CloseCommand, enabled ? 0u : GrayedMenuItem) == uint.MaxValue)
            return false;
        PInvoke.DrawMenuBar(target);
        return WindowsHost.Find(target) == this;
    }

    private bool SetCaptionButton(ref bool? preference, WINDOW_STYLE flag, bool enabled)
    {
        if (Handle.IsNull || changingCaptionButton) return false;
        if (Fullscreen)
        {
            savedStyle = WithCaptionButton(savedStyle, flag, enabled);
            preference = enabled;
            return true;
        }

        HWND target = Handle;
        const WINDOW_LONG_PTR_INDEX index = WINDOW_LONG_PTR_INDEX.GWL_STYLE;
        int previous = PInvoke.GetWindowLong(target, index);
        int next = WithCaptionButton(previous, flag, enabled);
        if (previous == next)
        {
            preference = enabled;
            return true;
        }
        bool? previousPreference = preference;
        preference = enabled;
        changingCaptionButton = true;
        try
        {
            PInvoke.SetWindowLong(target, index, next);
            if (PInvoke.SetWindowPos(target, default, 0, 0, 0, 0, RefreshFrame) &&
                WindowsHost.Find(target) == this &&
                (PInvoke.GetWindowLong(target, index) & (int)flag) == (next & (int)flag))
                return true;
            preference = previousPreference;
            if (WindowsHost.Find(target) == this)
            {
                var style = PInvoke.GetWindowLong(target, index);
                PInvoke.SetWindowLong(target, index, WithCaptionButton(style, flag, (previous & (int)flag) != 0));
                PInvoke.SetWindowPos(target, default, 0, 0, 0, 0, RefreshFrame);
            }
            return false;
        }
        finally { changingCaptionButton = false; }
    }

    private static int WithCaptionButton(int style, WINDOW_STYLE flag, bool enabled) =>
        enabled ? style | (int)flag : style & ~(int)flag;

    private int ApplyCaptionButtonPreferences(int style)
    {
        if (canMinimize is bool minimize) style = WithCaptionButton(style, WINDOW_STYLE.WS_MINIMIZEBOX, minimize);
        if (canMaximize is bool maximize) style = WithCaptionButton(style, WINDOW_STYLE.WS_MAXIMIZEBOX, maximize);
        return style;
    }

    private bool BlocksCaptionCommand(uint command) => (command & 0xfff0) switch
    {
        MinimizeCommand => canMinimize == false,
        MaximizeCommand => canMaximize == false,
        CloseCommand => canClose == false,
        _ => false
    };
}
