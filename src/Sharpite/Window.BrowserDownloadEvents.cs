using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Sharpite;

/// <summary>Describes a browser download before the host chooses a destination.</summary>
/// <param name="Url">The source URL reported by the webview.</param>
/// <param name="SuggestedName">The webview's suggested file name, if available.</param>
public sealed record BrowserDownloadRequest(string Url, string SuggestedName);

/// <summary>Describes a completion or interruption reported by the webview for a hosted download.</summary>
/// <param name="Url">The source URL.</param>
/// <param name="Destination">The chosen absolute file path.</param>
/// <param name="Succeeded">Whether the webview reported successful completion.</param>
public sealed record BrowserDownloadResult(string Url, string Destination, bool Succeeded);

public sealed partial class WindowOptions
{
    internal Func<BrowserDownloadRequest, string?>? BrowserDownloadDestination { get; private set; }
    internal Action<BrowserDownloadResult>? BrowserDownloadCompleted { get; private set; }

    /// <summary>Lets trusted host code choose destinations for this window's browser downloads.</summary>
    /// <param name="destination">A synchronous UI-thread callback returning an absolute destination, or null to cancel.</param>
    /// <param name="completed">Called once on the UI thread when a chosen download completes or is interrupted.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Windows WebView2, Linux WebKitGTK, and macOS 11.3 or later are supported. The host chooses trusted paths;
    /// concurrent filesystem changes can race the existence check and WebView2 may overwrite an existing file.
    /// WebView2 can automatically resume some interrupted downloads after the callback.
    /// Callbacks are not exposed to the page. A callback is not delivered after the window closes.</remarks>
    public WindowOptions HandleBrowserDownloads(Func<BrowserDownloadRequest, string?> destination,
        Action<BrowserDownloadResult>? completed = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        BrowserDownloadDestination = destination;
        BrowserDownloadCompleted = completed;
        return this;
    }
}

public sealed partial class Window
{
    private readonly Func<BrowserDownloadRequest, string?>? browserDownloadDestination;
    private readonly Action<BrowserDownloadResult>? browserDownloadCompleted;
    private long browserDownloadTicket;
    private static long nextBrowserDownloadTicket;
    private static readonly ConcurrentDictionary<long, WeakReference<Window>> downloadWindows = new();

    private bool PrepareHostBrowserDownloads()
    {
        if (browserDownloadDestination is null) return false;
        if (browserDownloadsDisabled) throw new InvalidOperationException("Choose either download blocking or host-directed downloads.");
        if (app.Backend != WebViewBackend.System || !(Native.Windows || OperatingSystem.IsLinux() || OperatingSystem.IsMacOSVersionAtLeast(11, 3)))
            throw new PlatformNotSupportedException("Host-directed browser downloads require Windows WebView2, Linux WebKitGTK, or macOS 11.3 or later.");
        foreach (var registration in downloadWindows)
            if (!registration.Value.TryGetTarget(out _)) downloadWindows.TryRemove(registration.Key, out _);
        browserDownloadTicket = Interlocked.Increment(ref nextBrowserDownloadTicket);
        if (!downloadWindows.TryAdd(browserDownloadTicket, new(this))) throw new InvalidOperationException("Duplicate download registration.");
        try
        {
            if (Native.PrepareHostBrowserDownloads(Id, browserDownloadTicket) == 0)
                throw new InvalidOperationException("Could not prepare browser download handling.");
            return true;
        }
        catch (EntryPointNotFoundException error)
        {
            ReleaseHostBrowserDownloads();
            throw new PlatformNotSupportedException("The native adapter does not support host-directed browser downloads.", error);
        }
        catch { ReleaseHostBrowserDownloads(); throw; }
    }

    private void ReleaseHostBrowserDownloads()
    {
        if (browserDownloadTicket != 0) downloadWindows.TryRemove(browserDownloadTicket, out _);
        browserDownloadTicket = 0;
    }

    internal static unsafe int BrowserDownloadCallback(long ticket, int phase, int success, byte* url, byte* suggested, byte* output, int capacity) // sonda-ignore: cs/unsafe-code -- The native callback borrows strings and a bounded destination buffer.
    {
        if (!downloadWindows.TryGetValue(ticket, out var weak) || !weak.TryGetTarget(out var window) ||
            !window.app.TryGetWindow(window.Name, out var live) || !ReferenceEquals(live, window)) return 0;
        try
        {
            string source = Marshal.PtrToStringUTF8((nint)url) ?? "";
            string detail = Marshal.PtrToStringUTF8((nint)suggested) ?? "";
            if (phase == 1)
            {
                string? path = window.browserDownloadDestination?.Invoke(new(source, Path.GetFileName(detail)));
                if (path is null || !Path.IsPathFullyQualified(path) || File.Exists(path) || Directory.Exists(path)) return 0;
                byte[] encoded = new UTF8Encoding(false, true).GetBytes(path);
                if (encoded.Length >= capacity || encoded.AsSpan().Contains((byte)0) || output is null) return 0;
                encoded.CopyTo(new Span<byte>(output, capacity));
                output[encoded.Length] = 0;
                return 1;
            }
            if (phase == 2) window.browserDownloadCompleted?.Invoke(new(source, detail, success != 0));
        }
        catch (Exception error) { window.app.Report(new("download", error.Message, window.Name, Exception: error)); }
        return 0;
    }
}

internal static partial class Native
{
    [LibraryImport(Library, EntryPoint = "sp_browser_download_prepare")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial int sp_browser_download_prepare(int id, long ticket, delegate* unmanaged[Cdecl]<long, int, int, byte*, byte*, byte*, int, int> callback); // sonda-ignore: cs/unsafe-code -- Static callback remains valid for the process lifetime.
    [LibraryImport(Library, EntryPoint = "sp_browser_download_cancel")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void CancelHostBrowserDownloads(int id);
    internal static unsafe int PrepareHostBrowserDownloads(int id, long ticket) => sp_browser_download_prepare(id, ticket, &OnBrowserDownload); // sonda-ignore: cs/unsafe-code -- Static unmanaged callback.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnBrowserDownload(long ticket, int phase, int success, byte* url, byte* detail, byte* output, int capacity) => // sonda-ignore: cs/unsafe-code -- Input is valid only for this native call.
        Window.BrowserDownloadCallback(ticket, phase, success, url, detail, output, capacity);
}
