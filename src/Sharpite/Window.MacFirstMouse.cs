using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool MacAcceptFirstMouse;

    /// <summary>Allows the initial click on an inactive macOS window to reach its webview.</summary>
    /// <param name="enabled">Whether to accept the first mouse click. The default is false.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions AcceptMacFirstMouse(bool enabled = true)
    {
        MacAcceptFirstMouse = enabled;
        return this;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_first_mouse_prepare(int id);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_mac_first_mouse_cancel(int id);
}

public sealed partial class Window
{
    private readonly bool macAcceptFirstMouse;
    private bool macFirstMousePrepared;

    private void PrepareMacFirstMouse()
    {
        if (!macAcceptFirstMouse) return;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Accepting the first mouse click requires the macOS system webview.");
        try
        {
            if (Native.sp_mac_first_mouse_prepare(Id) == 0)
                throw new InvalidOperationException("Could not prepare the macOS first-click policy.");
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support the macOS first-click policy.", ex);
        }
        macFirstMousePrepared = true;
    }

    private void CancelMacFirstMouse()
    {
        if (!macFirstMousePrepared) return;
        macFirstMousePrepared = false;
        Native.sp_mac_first_mouse_cancel(Id);
    }
}
