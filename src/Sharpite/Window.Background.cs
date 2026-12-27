using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Changes the native window background.</summary>
    /// <remarks>On Windows this sets the Win32 client color and ignores alpha. On macOS and Linux this requires the system webview, and non-opaque colors require <see cref="WindowOptions.TransparentBackground"/>. Linux requires the GTK 3 adapter. Opaque webview content can cover the native window background.</remarks>
    public Task SetWindowBackgroundColorAsync(byte red, byte green, byte blue, byte alpha = 255) => app.DispatchAsync(() =>
    {
        if (Native.Windows)
        {
            if (WindowsHost.Find(Id)?.SetClientBackground(red, green, blue) != true)
                throw new InvalidOperationException("The native window is unavailable or could not change its background color.");
            return;
        }
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Native window background color requires Windows, macOS with WKWebView, or Linux with the GTK 3 system adapter.");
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
