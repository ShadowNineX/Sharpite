using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Changes the native window background on macOS.</summary>
    /// <remarks>Use <see cref="WindowOptions.TransparentBackground"/> to show the native background beneath the webview and to enable non-opaque colors. Opaque page content can cover the window background.</remarks>
    public Task SetWindowBackgroundColorAsync(byte red, byte green, byte blue, byte alpha = 255) => app.DispatchAsync(() =>
    {
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Native window background color requires the macOS system webview.");
        if (alpha != 255 && !Options.Transparent)
            throw new InvalidOperationException("A non-opaque window background requires a transparent window.");
        try
        {
            if (Native.sp_window_set_background_color(Id, red, green, blue, alpha) == 0)
                throw new InvalidOperationException("The native window is unavailable or could not change its background color.");
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support window background color.", ex);
        }
    });
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_set_background_color(int id, byte red, byte green, byte blue, byte alpha);
}
