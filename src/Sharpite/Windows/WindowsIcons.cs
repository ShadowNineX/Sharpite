using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0")]
internal static class WindowsIcons
{
    // Both handles are owned here. Native windows and the tray only borrow them;
    // callers must stop using old handles before replacing or releasing them.
    private static HICON small, large;
    private static HICON runtimeSmall, runtimeLarge;
    internal static nint Small => (nint)small;
    internal static nint Large => (nint)large;
    internal static nint CurrentSmall => (nint)runtimeSmall != 0 ? (nint)runtimeSmall : Small;
    internal static nint CurrentLarge => (nint)runtimeLarge != 0 ? (nint)runtimeLarge : Large;

    internal static void Load(string entry)
    {
        Span<HICON> big = stackalloc HICON[1];
        Span<HICON> little = stackalloc HICON[1];
        PInvoke.ExtractIconEx(entry, 0, big, little);
        var fallback = little[0];
        if ((nint)fallback == 0)
            fallback = PInvoke.CopyIcon((nint)big[0] != 0 ? big[0] : DefaultIcon());
        Replace(big[0], fallback);
    }

    internal static int UseFile(string path)
    {
        if (!TryLoadFile(path, out var big, out var little)) return 0;
        Replace(big, little);
        return 1;
    }

    // On success the caller owns both handles.
    internal static bool TryLoadFile(string path, out HICON big, out HICON little)
    {
        big = little = default;
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetExtension(path), ".ico", StringComparison.OrdinalIgnoreCase)) return false;
        big = LoadFile(path, SYSTEM_METRICS_INDEX.SM_CXICON, SYSTEM_METRICS_INDEX.SM_CYICON);
        if ((nint)big == 0) return false;
        little = LoadFile(path, SYSTEM_METRICS_INDEX.SM_CXSMICON, SYSTEM_METRICS_INDEX.SM_CYSMICON);
        if ((nint)little != 0) return true;
        PInvoke.DestroyIcon(big);
        big = default;
        return false;
    }

    internal static bool SetRuntime(string? path, Action refreshWindows)
    {
        HICON nextLarge = default, nextSmall = default;
        if (path is not null && !TryLoadFile(path, out nextLarge, out nextSmall)) return false;
        var oldLarge = runtimeLarge;
        var oldSmall = runtimeSmall;
        runtimeLarge = nextLarge;
        runtimeSmall = nextSmall;
        try { refreshWindows(); }
        finally
        {
            if ((nint)oldLarge != 0) PInvoke.DestroyIcon(oldLarge);
            if ((nint)oldSmall != 0) PInvoke.DestroyIcon(oldSmall);
        }
        return true;
    }

    internal static void Release()
    {
        if ((nint)runtimeLarge != 0) PInvoke.DestroyIcon(runtimeLarge);
        if ((nint)runtimeSmall != 0) PInvoke.DestroyIcon(runtimeSmall);
        runtimeLarge = runtimeSmall = default;
        Replace(default, default);
    }

    private static void Replace(HICON newLarge, HICON newSmall)
    {
        if ((nint)large != 0) PInvoke.DestroyIcon(large);
        if ((nint)small != 0) PInvoke.DestroyIcon(small);
        large = newLarge;
        small = newSmall;
    }

    // MAKEINTRESOURCE points to the shared system icon; CopyIcon owns the result.
    private static unsafe HICON DefaultIcon() => PInvoke.LoadIcon(default(HINSTANCE), new PCWSTR((char*)32512)); // sonda-ignore: cs/unsafe-code

    // LoadImage consumes the path only for the duration of this call and returns an owned icon.
    private static unsafe HICON LoadFile(string path, SYSTEM_METRICS_INDEX width, SYSTEM_METRICS_INDEX height) // sonda-ignore: cs/unsafe-code
    {
        fixed (char* name = path)
            return (HICON)(nint)PInvoke.LoadImage(default(HINSTANCE), new PCWSTR(name), GDI_IMAGE_TYPE.IMAGE_ICON,
                PInvoke.GetSystemMetrics(width), PInvoke.GetSystemMetrics(height), IMAGE_FLAGS.LR_LOADFROMFILE);
    }
}
