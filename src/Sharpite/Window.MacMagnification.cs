using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool? MacMagnification;

    /// <summary>Sets whether magnify gestures can scale this window's macOS system webview.</summary>
    /// <param name="allowed">Whether to allow user magnification. Use null to follow WebKit's default.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowMacMagnification(bool? allowed = true)
    {
        MacMagnification = allowed;
        return this;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_magnification_prepare(int id, int allowed);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_mac_magnification_cancel(int id);
}

public sealed partial class Window
{
    private readonly bool? macMagnification;

    private bool PrepareMacMagnification()
    {
        if (macMagnification is not { } allowed) return false;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Configuring magnification gestures requires the macOS system webview.");
        int status;
        try { status = Native.sp_mac_magnification_prepare(Id, allowed ? 1 : 0); }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support macOS magnification configuration.", ex);
        }
        if (status < 0)
            throw new PlatformNotSupportedException("This version of WKWebView does not expose magnification gesture configuration.");
        if (status == 0)
            throw new InvalidOperationException("Could not prepare the macOS magnification gesture setting.");
        return true;
    }
}
