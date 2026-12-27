using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool MacLinkPreviewsDisabled;

    /// <summary>Disables the macOS WKWebView link preview for this window.</summary>
    /// <param name="disabled">Whether to disable link previews. The default is false.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions DisableMacLinkPreviews(bool disabled = true)
    {
        MacLinkPreviewsDisabled = disabled;
        return this;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_link_preview_prepare(int id);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_mac_link_preview_cancel(int id);
}

public sealed partial class Window
{
    private readonly bool macLinkPreviewsDisabled;
    private bool macLinkPreviewPrepared;

    private void PrepareMacLinkPreview()
    {
        if (!macLinkPreviewsDisabled) return;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Disabling link previews requires the macOS system webview.");
        try
        {
            if (Native.sp_mac_link_preview_prepare(Id) == 0)
                throw new InvalidOperationException("Could not prepare the macOS link preview policy.");
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support the macOS link preview policy.", ex);
        }
        macLinkPreviewPrepared = true;
    }

    private void CancelMacLinkPreview()
    {
        if (!macLinkPreviewPrepared) return;
        macLinkPreviewPrepared = false;
        Native.sp_mac_link_preview_cancel(Id);
    }
}
