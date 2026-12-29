using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal double? MacMinimumFontSize { get; private set; }

    /// <summary>Sets the minimum text size for this window's macOS system webview.</summary>
    /// <param name="points">A finite nonnegative number of points, or null to leave WebKit's default.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions UseMacWebViewMinimumFontSize(double? points)
    {
        if (points is { } size && (!double.IsFinite(size) || size < 0))
            throw new ArgumentOutOfRangeException(nameof(points));
        MacMinimumFontSize = points;
        return this;
    }
}

public sealed partial class Window
{
    private readonly double? macMinimumFontSize;

    private bool PrepareMacMinimumFontSize()
    {
        if (macMinimumFontSize is not { } points) return false;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Configuring the minimum font size requires the macOS system webview.");
        int status;
        try { status = Native.sp_mac_minimum_font_size_prepare(Id, points); }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support macOS minimum font size configuration.", ex);
        }
        if (status < 0)
            throw new PlatformNotSupportedException("This version of WKWebView does not expose minimum font size configuration.");
        if (status == 0)
            throw new InvalidOperationException("Could not prepare the macOS minimum font size setting.");
        return true;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_minimum_font_size_prepare(int id, double points);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_mac_minimum_font_size_cancel(int id);
}
