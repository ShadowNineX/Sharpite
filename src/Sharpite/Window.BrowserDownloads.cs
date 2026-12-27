using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool BrowserDownloadsDisabled { get; private set; }

    /// <summary>Blocks browser downloads from this window in the system webview.</summary>
    /// <remarks>On macOS this option requires macOS 11.3 or later.</remarks>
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
        bool mac = OperatingSystem.IsMacOS();
        if (app.Backend != WebViewBackend.System || (!mac && !OperatingSystem.IsLinux()))
            throw new PlatformNotSupportedException("Browser download blocking requires a desktop system webview.");
        if (mac && !OperatingSystem.IsMacOSVersionAtLeast(11, 3))
            throw new PlatformNotSupportedException("Browser download blocking requires macOS 11.3 or later.");
        try
        {
            int prepared = mac ? Native.sp_mac_block_downloads_prepare(Id) : Native.sp_linux_block_downloads_prepare(Id);
            if (prepared == 0)
                throw new InvalidOperationException("Could not prepare the browser download policy.");
            return true;
        }
        catch (EntryPointNotFoundException e)
        {
            throw new PlatformNotSupportedException("The native adapter does not support browser download blocking.", e);
        }
    }

    private void CancelBrowserDownloadPolicy()
    {
        if (OperatingSystem.IsMacOS()) Native.sp_mac_block_downloads_cancel(Id);
        else Native.sp_linux_block_downloads_cancel(Id);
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

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sp_mac_block_downloads_prepare(int id);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void sp_mac_block_downloads_cancel(int id);
}
