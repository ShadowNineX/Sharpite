using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool PrivateBrowserSession { get; private set; }

    /// <summary>Starts this window in a private session of the desktop system webview.</summary>
    /// <param name="enabled">Whether to use private browsing.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>The session is isolated from other windows, including windows with the same profile name.
    /// Windows uses WebView2 InPrivate, which can create a user data folder on disk.</remarks>
    public WindowOptions UsePrivateBrowserSession(bool enabled = true)
    {
        PrivateBrowserSession = enabled;
        return this;
    }
}

public sealed partial class Window
{
    private bool PreparePrivateBrowserSession()
    {
        if (!Options.PrivateBrowserSession || Native.Windows) return false;
        try
        {
            if (Native.sp_private_webview_prepare(Id) == 0)
                throw new InvalidOperationException("Could not prepare an isolated private browser session.");
            return true;
        }
        catch (EntryPointNotFoundException e)
        {
            throw new PlatformNotSupportedException("The native adapter does not support private browser sessions.", e);
        }
    }
}

internal static partial class Native
{
    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sp_private_webview_prepare(int id);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void sp_private_webview_cancel(int id);
}
