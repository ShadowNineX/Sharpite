using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool WebView2FileDrops { get; private set; }

    /// <summary>Lets a local Windows WebView2 page keep HTML drag and drop while the host accepts dropped disk files.</summary>
    /// <returns>This configuration.</returns>
    /// <remarks>Use this mode for committed drops. Use <see cref="TrackFileDrags"/> for native drag phases.</remarks>
    public WindowOptions UseWebView2FileDrops()
    {
        Drops = WebView2FileDrops = true;
        return this;
    }
}

public sealed partial class Window
{
    private bool UsesWebView2FileDrops => Options.Drops && Options.WebView2FileDrops;

    private void CheckWebView2FileDrops()
    {
        if (!UsesWebView2FileDrops) return;
        if (!Native.Windows || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Browser-compatible file drops require Windows WebView2.");
        if (!IsLocalDesktopPage || Options.FileDragEvents)
            throw new InvalidOperationException("Browser-compatible file drops require a local JavaScript window in committed-drop mode.");
    }

    private void ConfigureWebView2FileDrops()
    {
        try
        {
            if (SharpiteApp.EnableWebView2FileDrops(Id, Options.WindowsMaskEnabled)) return;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support WebView2 browser-compatible file drops.", ex);
        }
        throw new InvalidOperationException("Could not enable WebView2 browser-compatible file drops.");
    }

    internal Document? WebView2DropDocument(string header, string source)
    {
        if (!UsesWebView2FileDrops || !IsLocalDesktopPage || location is null ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) || !WebOrigin.Matches(uri, location) || !Permitted(uri))
            return null;
        return document is { } active && BridgeScript.IsBrowserFileDrop(header, secret, active.Id) ? active : null;
    }

    internal void DeliverWebView2Drop(Document recipient, IReadOnlyList<string> files)
    {
        foreach (var path in files)
        {
            if (!app.IsCurrentWindow(this) || !ReferenceEquals(document, recipient)) break;
            FileDrop(path);
        }
    }
}

public sealed partial class SharpiteApp
{
    internal static unsafe bool EnableWebView2FileDrops(int id, bool composition) // sonda-ignore: cs/unsafe-code
        => (composition
            ? Native.sp_webview_composition_browser_file_drop(id, &ReceiveWebView2FileDrop)
            : Native.sp_webview_browser_file_drop(id, &ReceiveWebView2FileDrop)) != 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReceiveWebView2FileDrop(int id, nint header, nint source, nint paths, int count)
    {
        if (count is < 0 or > 64 || (paths == 0) != (count == 0) || header == 0 || source == 0 ||
            current is not { IsUiThread: true, quitting: false, running: true } app ||
            !app.windows.TryGetValue(id, out var window)) return 0;

        try
        {
            var message = Marshal.PtrToStringUTF8(header)!;
            var sender = Marshal.PtrToStringUTF8(source)!;
            if (window.WebView2DropDocument(message, sender) is not { } recipient) return 0;
            if (count == 0) return 1;

            var files = new List<string>(count);
            for (int index = 0; index < count; index++)
            {
                var path = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(paths, index * IntPtr.Size));
                if (path is null || !Path.IsPathFullyQualified(path)) return 0;
                files.Add(path);
            }

            window.DeliverWebView2Drop(recipient, files);
            return 1;
        }
        catch (Exception ex)
        {
            app.Report(new("file drag", ex.Message, window.Name, Exception: ex));
            return 0;
        }
    }
}

internal static unsafe partial class Native // sonda-ignore: cs/unsafe-code
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_webview_browser_file_drop(int id,
        delegate* unmanaged[Cdecl]<int, nint, nint, nint, int, int> callback);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_webview_composition_browser_file_drop(int id,
        delegate* unmanaged[Cdecl]<int, nint, nint, nint, int, int> callback);
}
