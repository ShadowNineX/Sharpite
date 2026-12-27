using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Changes the system webview background beneath page content.</summary>
    /// <remarks>Supported on Windows and Linux system webviews. Page CSS can cover this color. A fully transparent background requires a window created with <see cref="WindowOptions.TransparentBackground"/>; translucent output also depends on the window and compositor. On Windows, nonzero alpha is treated as opaque. This does not change the native window background.</remarks>
    /// <param name="red">Red channel from 0 to 255.</param>
    /// <param name="green">Green channel from 0 to 255.</param>
    /// <param name="blue">Blue channel from 0 to 255.</param>
    /// <param name="alpha">Alpha channel from 0 to 255.</param>
    /// <returns>A task completed after the native webview accepts and reports the requested color.</returns>
    public Task SetWebViewBackgroundColorAsync(byte red, byte green, byte blue, byte alpha = 255) => app.DispatchAsync(() =>
    {
        if (app.Backend != WebViewBackend.System || !(Native.Windows || OperatingSystem.IsLinux()))
            throw new PlatformNotSupportedException("Webview background color requires the Windows or Linux system webview.");
        if (alpha == 0 && !Options.Transparent)
            throw new InvalidOperationException("A transparent webview background requires a transparent window.");
        try
        {
            if (Native.sp_webview_set_background_color(Id, red, green, blue, alpha) == 0)
                throw new InvalidOperationException("The webview is unavailable or could not change its background color.");
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support webview background color.", ex);
        }
    });
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_webview_set_background_color(int id, byte red, byte green, byte blue, byte alpha);
}
