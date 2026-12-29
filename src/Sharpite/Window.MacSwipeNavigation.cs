using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool? MacSwipeNavigation;

    /// <summary>Sets whether back and forward swipe gestures navigate the macOS system webview's history.</summary>
    /// <param name="enabled">Whether to allow back and forward swipes. Use null to follow WebKit's default.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowMacSwipeNavigation(bool? enabled = true)
    {
        MacSwipeNavigation = enabled;
        return this;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_window_mac_swipe_navigation_prepare(int id, int allowed);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_window_mac_swipe_navigation_cancel(int id);
}

public sealed partial class Window
{
    private readonly bool? macSwipeNavigation;

    private bool PrepareMacSwipeNavigation()
    {
        if (macSwipeNavigation is not { } allowed) return false;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Configuring swipe navigation requires the macOS system webview.");
        int status;
        try { status = Native.sp_window_mac_swipe_navigation_prepare(Id, allowed ? 1 : 0); }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support macOS swipe navigation configuration.", ex);
        }
        if (status < 0)
            throw new PlatformNotSupportedException("This version of WKWebView does not expose swipe navigation configuration.");
        if (status == 0)
            throw new InvalidOperationException("Could not prepare the macOS swipe navigation setting.");
        return true;
    }
}
