using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool MacFullscreenEscapeExitPrevented { get; private set; }

    /// <summary>Keeps this macOS window in its native full-screen Space when AppKit handles Escape.</summary>
    /// <param name="enabled">Whether to prevent the native full-screen exit action.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>
    /// Applies to ordinary macOS System windows. Web content can still handle Escape, and the window can
    /// still exit full screen through the native toggle. Existing cursor release and transient dismissal
    /// handle Escape as usual. This option leaves current-space full screen unchanged.
    /// </remarks>
    public WindowOptions PreventMacEscapeFromExitingFullscreen(bool enabled = true)
    {
        MacFullscreenEscapeExitPrevented = enabled;
        return this;
    }
}

public sealed partial class Window
{
    internal bool MacFullscreenEscapeExitPrevented { get; }

    private bool PrepareMacFullscreenEscape()
    {
        if (!MacFullscreenEscapeExitPrevented) return false;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Preventing Escape from exiting native full screen requires the macOS System backend.");
        if (IsMacNotch)
            throw new InvalidOperationException("A macOS notch panel does not support native full screen.");
        try
        {
            if (Native.sp_mac_fullscreen_escape_prepare(Id) == 0)
                throw new InvalidOperationException("Could not prepare the macOS full-screen Escape policy.");
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support the macOS full-screen Escape policy.", ex);
        }
        return true;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_fullscreen_escape_prepare(int id);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_mac_fullscreen_escape_cancel(int id);
}
