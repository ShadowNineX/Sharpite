using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool BrowserDownloadsDisabled { get; private set; }

    /// <summary>Blocks browser downloads from this window in WebView2 or WebKitGTK.</summary>
    /// <param name="disabled">Whether to block downloads initiated by this webview.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions DisableBrowserDownloads(bool disabled = true)
    {
        BrowserDownloadsDisabled = disabled;
        return this;
    }
}

public sealed partial class Window
{
    private readonly bool browserDownloadsDisabled;

    private bool PrepareBrowserDownloadPolicy()
    {
        if (!browserDownloadsDisabled || Native.Windows) return false;
        if (!OperatingSystem.IsLinux() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Browser download blocking requires WebView2 or the WebKitGTK system webview.");
        try
        {
            if (Native.sp_linux_block_downloads_prepare(Id) == 0)
                throw new InvalidOperationException("Could not prepare the WebKitGTK download policy.");
            return true;
        }
        catch (EntryPointNotFoundException e)
        {
            throw new PlatformNotSupportedException("The native adapter does not support WebKitGTK download blocking.", e);
        }
    }
}

internal static partial class Native
{
    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sp_linux_block_downloads_prepare(int id);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void sp_linux_block_downloads_cancel(int id);
}
