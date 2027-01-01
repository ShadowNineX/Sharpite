using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed partial class WindowsFrame
{
    private HICON customLarge, customSmall, transparentSmall;

    private nint SmallIcon => (nint)customSmall != 0 ? (nint)customSmall :
        IsNativeChild ? WindowsIcons.Small : WindowsIcons.CurrentSmall;

    internal nint CaptionSmallIconOverride => (nint)transparentSmall == 0 ? 0 : SmallIcon;

    internal bool SetIcon(string? path)
    {
        HICON large = default, small = default;
        if (path is not null && !WindowsIcons.TryLoadFile(path, out large, out small)) return false;
        var oldLarge = customLarge;
        var oldSmall = customSmall;
        customLarge = large;
        customSmall = small;
        ApplyIcons();
        if ((nint)oldLarge != 0) PInvoke.DestroyIcon(oldLarge);
        if ((nint)oldSmall != 0) PInvoke.DestroyIcon(oldSmall);
        return true;
    }

    internal void RefreshApplicationIcon()
    {
        if (Handle.IsNull || IsNativeChild || (nint)customLarge != 0 || (nint)customSmall != 0) return;
        ApplyIcons();
    }

    private void ApplyIcons()
    {
        nint large = (nint)customLarge != 0 ? (nint)customLarge :
            IsNativeChild ? WindowsIcons.Large : WindowsIcons.CurrentLarge;
        PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, (WPARAM)(nuint)1, (LPARAM)large);
        ApplySmallIcon();
    }

    private void ApplySmallIcon() => PInvoke.SendMessage(Handle, PInvoke.WM_SETICON, default,
        (LPARAM)((nint)transparentSmall != 0 ? (nint)transparentSmall : SmallIcon));

    internal bool SetCaptionIconVisible(bool visible)
    {
        if (Handle.IsNull || IsNativeChild) return false;
        var old = transparentSmall;
        if (visible == ((nint)old == 0)) return true;

        if (visible) transparentSmall = default;
        else transparentSmall = CreateTransparentIcon();
        if (!visible && (nint)transparentSmall == 0) return false;

        ApplySmallIcon();
        if ((nint)old != 0) PInvoke.DestroyIcon(old);
        return true;
    }

    private static unsafe HICON CreateTransparentIcon() // sonda-ignore: cs/unsafe-code -- CreateIcon consumes both fixed-size masks during this call.
    {
        const int size = 16;
        Span<byte> mask = stackalloc byte[size * size / 8];
        Span<byte> pixels = stackalloc byte[size * size * 4];
        mask.Fill(255);
        pixels.Clear();
        fixed (byte* andMask = mask, xorPixels = pixels)
            return PInvoke.CreateIcon(default, size, size, 1, 32, andMask, xorPixels);
    }

    internal void ReleaseWindowIcons()
    {
        var old = transparentSmall;
        transparentSmall = default;
        SetIcon(null);
        if ((nint)old != 0) PInvoke.DestroyIcon(old);
    }
}
