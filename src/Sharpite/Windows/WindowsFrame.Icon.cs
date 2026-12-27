using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed partial class WindowsFrame
{
    private HICON customLarge, customSmall;

    internal bool SetIcon(string? path)
    {
        HICON large = default, small = default;
        if (path is not null && !WindowsIcons.TryLoadFile(path, out large, out small)) return false;
        nint defaultLarge = IsNativeChild ? WindowsIcons.Large : WindowsIcons.CurrentLarge;
        nint defaultSmall = IsNativeChild ? WindowsIcons.Small : WindowsIcons.CurrentSmall;
        PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, (WPARAM)(nuint)1, (LPARAM)((nint)large != 0 ? (nint)large : defaultLarge));
        PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, (WPARAM)(nuint)0, (LPARAM)((nint)small != 0 ? (nint)small : defaultSmall));
        if ((nint)customLarge != 0) PInvoke.DestroyIcon(customLarge);
        if ((nint)customSmall != 0) PInvoke.DestroyIcon(customSmall);
        customLarge = large;
        customSmall = small;
        return true;
    }

    internal void RefreshApplicationIcon()
    {
        if (Handle.IsNull || IsNativeChild || (nint)customLarge != 0 || (nint)customSmall != 0) return;
        PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, (WPARAM)(nuint)1, (LPARAM)WindowsIcons.CurrentLarge);
        PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, (WPARAM)(nuint)0, (LPARAM)WindowsIcons.CurrentSmall);
    }
}
