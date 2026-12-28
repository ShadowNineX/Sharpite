using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_chromium_mode();
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_chromium_parent")]
    private static partial nuint sp_chromium_parent_native(int id, out int width, out int height);
    internal static nuint sp_chromium_parent(int id, out int width, out int height) => Windows
        ? WindowsHost.Parent(id, out width, out height) : sp_chromium_parent_native(id, out width, out height);
}

[JsonSerializable(typeof(ChromiumWindow))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class ChromiumJson : JsonSerializerContext;

internal sealed record ChromiumWindow(string Parent, int Width, int Height, string Url, string Profile, bool Remote,
    string[] Origins, int Scale = 1, bool AssetMiddleware = false, string[]? ResourceOrigins = null,
    bool ViteAssetMiddleware = false);

internal sealed class ChromiumHost : IDisposable
{
    private readonly SharpiteApp app;
    private readonly Process browser;
    private readonly ChromiumShutdown shutdown = new();
    private readonly ChromiumCommands output = new();
    private sealed class AssetRead(AssetBody body)
    {
        internal AssetBody Body { get; } = body;
        internal bool Reading { get; set; }
    }

    private readonly Dictionary<(int Window, int Ticket), AssetRead> assetBodies = [];
    private readonly Dictionary<int, (int Width, int Height, int Scale)> sizes = [];
    internal bool Wayland { get; }
    private readonly Dictionary<int, Timer> opening = [];
    private readonly Dictionary<int, Timer> closing = [];
    private readonly HashSet<int> deferredClose = [];
    private bool deferredQuit, failed;
    private readonly Task reader, writer;
    private volatile bool disposing;

    internal static string Prepare()
    {
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The bundled Chromium backend requires Windows or Linux x64.");
        var file = Path.Combine(AppContext.BaseDirectory, "chromium",
            OperatingSystem.IsWindows() ? "sharpite_browser.exe" : "sharpite_browser");
        if (!File.Exists(file))
            throw new InvalidOperationException($"Missing the Sharpite Chromium runtime. Install Sharpite.Chromium.{RuntimeInformation.RuntimeIdentifier} " +
                "at the same version as Sharpite and set SharpiteBundleChromium=true.");
        if (OperatingSystem.IsLinux() && Native.sp_chromium_mode() == 0)
            throw new PlatformNotSupportedException("Chromium cannot attach to this desktop. Linux requires Wayland or X11.");
        return file;
    }

    internal ChromiumHost(SharpiteApp app, string path)
    {
        this.app = app;
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify),
            "Sharpite", SharpiteApp.StorageKey(app.Info.Id), "Chromium");
        if (!Path.IsPathFullyQualified(cache))
            throw new DirectoryNotFoundException("The local application data directory is unavailable.");
        Directory.CreateDirectory(cache);
        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = Path.GetDirectoryName(path)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) start.KillOnParentExit = true;
        start.Environment["SHARPITE_CEF_CACHE"] = cache;
        Wayland = OperatingSystem.IsLinux() && Native.sp_chromium_wayland() != 0;
        // The helper must follow GTK's actual connection, including fallback
        // from an unavailable preferred display in a dual-display session.
        if (OperatingSystem.IsLinux()) start.Environment["GDK_BACKEND"] = Wayland ? "wayland" : "x11";
        if (Wayland)
        {
            start.Environment["SHARPITE_CEF_WAYLAND"] = "1";
            start.Environment.Remove("DISPLAY");
        }
        else start.Environment.Remove("SHARPITE_CEF_WAYLAND");
        browser = Process.Start(start) ?? throw new InvalidOperationException("Could not start Chromium.");
        reader = Task.Run(ReadLoop);
        writer = Task.Run(WriteLoop);
    }

    private async Task ReadLoop()
    {
        try
        {
            using var input = new BinaryReader(browser.StandardOutput.BaseStream);
            while (true)
            {
                var packet = BrowserPacket.Read(input);
                // Drain stdout through EOF even after the UI pump has stopped.
                if (disposing)
                {
                    shutdown.Observe(packet);
                    continue;
                }
                if (app.Stopping.IsCancellationRequested) continue;
                try
                {
                    // Bound outstanding messages even if the UI is in a modal dialog.
                    await app.DispatchAsync(() => app.HandleBrowserPacket(packet)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException &&
                                           app.Stopping.IsCancellationRequested)
                {
                    // Quit won the race with a queued UI callback. Keep draining.
                }
            }
        }
        catch (EndOfStreamException) when (disposing) { }
        catch (Exception ex) { Fail(ex); }
    }

    private async Task WriteLoop()
    {
        try
        {
            using var stream = new BinaryWriter(browser.StandardInput.BaseStream);
            await foreach (var packet in output.ReadAllAsync().ConfigureAwait(false))
                packet.Write(stream);
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception error)
    {
        if (disposing) return;
        app.Post(() =>
        {
            if (failed) return;
            failed = true;
            CancelTimers();
            var exitCode = browser.HasExited ? browser.ExitCode : (int?)null;
            var detail = exitCode is 21 or 24
                ? "Chromium is already running for this app ID. Use single-instance activation or a distinct app ID."
                : error.Message;
            app.Report(new("chromium", detail, Exception: error));
            Environment.ExitCode = 1;
            app.Quit();
        });
    }

    internal void Send(BrowserCommand command, int id, int value = 0, string text = "", byte[]? data = null)
    {
        if (Encoding.UTF8.GetByteCount(text) > BrowserPacket.MaxText)
        {
            app.Report(new("chromium", "A bridge message exceeds the 4 MiB UTF-8 limit."));
            return;
        }
        if (Diagnostics.Enabled && command == BrowserCommand.Send)
            Console.WriteLine($"Sharpite Chromium {id} send {text.Length}");
        if (!output.TryWrite(new(command, id, value, text, data ?? [])))
            Fail(new IOException("The Chromium command queue is full."));
    }

    internal void SendAsset(BrowserCommand command, int id, int ticket, Asset asset)
    {
        if (asset.Body is { } body && !assetBodies.TryAdd((id, ticket), new(body)))
        {
            body.Dispose();
            asset = FileAssets.Response(404);
        }
        // The helper distinguishes a buffered response (-1) from a stream
        // whose length is unknown (-2).
        // AssetBody.Length is signed and negative means unknown stream length.
        long length = asset.Body is null ? -1 : asset.Body.Length < 0 ? -2 : asset.Body.Length; // sonda-ignore: cs/collection-size-sign
        Send(command, id, ticket,
            FormattableString.Invariant($"{asset.Status}\n{asset.Mime}\n{length}\n{asset.Headers}"), asset.Bytes);
    }

    internal void ReadAssetBody(int id, int ticket, string request)
    {
        var metadata = request.AsSpan();
        int separator = metadata.IndexOf(' ');
        var key = (id, ticket);
        if (separator <= 0 ||
            !long.TryParse(metadata[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out long offset) ||
            !int.TryParse(metadata[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int size) ||
            size is <= 0 or > AssetBody.MaxChunk ||
            !assetBodies.TryGetValue(key, out var asset) || asset.Reading ||
            // AssetBody.Length is signed; only validate offsets against known nonnegative length.
            asset.Body.Length >= 0 && (offset >= asset.Body.Length || size > asset.Body.Length - offset)) // sonda-ignore: cs/collection-size-sign
        {
            Send(BrowserCommand.AssetBodyRead, id, ticket, "error");
            return;
        }
        asset.Reading = true;
        _ = Task.Run(() =>
        {
            var bytes = new byte[size];
            int count = asset.Body.Read(offset, bytes);
            if (count > 0 && count < size) Array.Resize(ref bytes, count);
            app.Post(() =>
            {
                if (disposing || assetBodies.GetValueOrDefault(key) != asset) return;
                asset.Reading = false;
                if (count <= 0 || count == asset.Body.Length - offset) ReleaseAssetBody(id, ticket);
                Send(BrowserCommand.AssetBodyRead, id, ticket, count < 0 ? "error" : "", count > 0 ? bytes : null);
            });
        });
    }

    internal void ReleaseAssetBody(int id, int ticket)
    {
        if (assetBodies.Remove((id, ticket), out var asset)) CloseAssetBody(asset);
    }

    private static void CloseAssetBody(AssetRead asset)
    {
        if (asset.Reading && asset.Body is FileAssetBody) _ = Task.Run(asset.Body.Dispose);
        else asset.Body.Dispose();
    }

    internal void Open(Window window, Uri uri, string script, string[] origins)
    {
        var parent = Native.sp_chromium_parent(window.Id, out var width, out var height);
        if (parent == 0) throw new InvalidOperationException("No Chromium parent window is available.");
        int scale = Wayland ? Native.sp_chromium_scale(window.Id) : 1;
        bool middleware = app.InterceptAssets && window.AcceptsAssetMiddleware;
        var options = new ChromiumWindow(parent.ToString(CultureInfo.InvariantCulture), width, height,
            uri.AbsoluteUri, window.ProfileKey, window.Options.Remote is not null, origins, scale,
            middleware, app.ResourceSchemeNames.Select(name => app.GetResourceOrigin(name).AbsoluteUri).ToArray(),
            middleware && window.Options.ResourceSchemeName is null && app.Assets.DevServer is not null);
        var text = JsonSerializer.Serialize(options, ChromiumJson.Default.ChromiumWindow);
        var data = Encoding.UTF8.GetBytes(script);
        if (Encoding.UTF8.GetByteCount(text) > BrowserPacket.MaxText || data.Length > BrowserPacket.MaxAsset)
            throw new InvalidOperationException("The Chromium window configuration exceeds the transport limits.");
        var id = window.Id;
        sizes[id] = (width, height, scale);
        opening.Add(id, new Timer(_ => app.Post(() =>
        {
            if (opening.ContainsKey(id)) Fail(new TimeoutException("Chromium did not attach within 30 seconds."));
        }), null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan));
        // Existing helpers ignore the Open value. New helpers publish titles only when requested.
        const int reportDocumentTitles = 1; // OPEN_REPORT_DOCUMENT_TITLES in the helper
        Send(window.PageJavaScriptDisabled ? BrowserCommand.OpenWithoutJavaScript : BrowserCommand.Open,
            id, value: reportDocumentTitles, text: text, data: data);
    }

    // Chromium must finish attaching its child before the native parent can
    // be destroyed. Preserve normal cancellation and tray policy when replayed.
    internal bool DeferClose(int id)
    {
        if (closing.ContainsKey(id)) return true;
        if (!opening.ContainsKey(id)) return false;
        deferredClose.Add(id);
        return true;
    }

    internal bool DeferQuit()
    {
        if (failed) return false;
        if (opening.Count == 0)
        {
            if (sizes.Count == 0) return false;
            foreach (var id in sizes.Keys) BeginClose(id);
        }
        deferredQuit = true;
        return true;
    }

    // Keep the native parent and its message pump alive until OnBeforeClose.
    // Destroying the parent first can strand the helper during shutdown.
    internal bool BeginClose(int id)
    {
        if (failed || !sizes.ContainsKey(id)) return false;
        if (closing.ContainsKey(id)) return true;
        closing.Add(id, new Timer(_ => app.Post(() =>
        {
            if (closing.ContainsKey(id)) Fail(new TimeoutException("Chromium did not detach within five seconds."));
        }), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan));
        Send(BrowserCommand.Close, id);
        return true;
    }

    internal bool IsDetached(int id) => !sizes.ContainsKey(id);

    internal void Detached(int id)
    {
        foreach (var key in assetBodies.Keys.Where(key => key.Window == id).ToArray())
            ReleaseAssetBody(key.Window, key.Ticket);
        if (closing.Remove(id, out var timer)) timer.Dispose();
        if (!sizes.Remove(id)) return;
        if (deferredQuit)
        {
            if (sizes.Count == 0) app.CompleteDeferredQuit();
        }
        else app.Post(() => Native.sp_close(id));
    }

    internal void Attached(int id, bool success = true)
    {
        if (!success) sizes.Remove(id);
        if (opening.Remove(id, out var timer)) timer.Dispose();
        if (deferredQuit && opening.Count == 0) app.CompleteDeferredQuit();
        else if (deferredClose.Remove(id)) app.Post(() => Native.sp_close(id));
    }

    internal void Resize(int id)
    {
        if (!sizes.TryGetValue(id, out var size) ||
            Native.sp_chromium_parent(id, out var width, out var height) == 0 ||
            width <= 0 || height <= 0) return;
        int scale = Wayland ? Native.sp_chromium_scale(id) : 1;
        if (size == (width, height, scale)) return;
        sizes[id] = (width, height, scale);
        Send(BrowserCommand.Resize, id, width, height.ToString(CultureInfo.InvariantCulture),
            Wayland ? Encoding.ASCII.GetBytes(scale.ToString(CultureInfo.InvariantCulture)) : null);
    }

    internal void Input(int id, string input)
    {
        if (Wayland && sizes.ContainsKey(id) && !closing.ContainsKey(id) && !disposing)
            Send(BrowserCommand.Input, id, text: input);
    }

    internal void Close(int id)
    {
        if (opening.Remove(id, out var timer)) timer.Dispose();
        deferredClose.Remove(id);
        if (closing.Remove(id, out var closeTimer)) closeTimer.Dispose();
        if (sizes.Remove(id)) Send(BrowserCommand.Close, id);
    }

    private void CancelTimers()
    {
        foreach (var timer in opening.Values) timer.Dispose();
        opening.Clear();
        foreach (var timer in closing.Values) timer.Dispose();
        closing.Clear();
    }

    public void Dispose()
    {
        var started = Stopwatch.GetTimestamp();
        disposing = true;
        foreach (var asset in assetBodies.Values) CloseAssetBody(asset);
        assetBodies.Clear();
        CancelTimers();
        output.Complete();
        // Closing stdin requests an orderly close of every browser, then CefShutdown.
        if (!shutdown.WaitForExit(browser.WaitForExit))
        {
            var detail = shutdown.Finalizing
                ? "CEF cleanup did not finish within the 15-second shutdown limit."
                : "Browser did not exit or acknowledge cleanup within five seconds.";
            app.Report(new("chromium", $"{detail} Terminating the helper."));
            if (!browser.HasExited) browser.Kill(entireProcessTree: true);
            browser.WaitForExit();
            Environment.ExitCode = 1;
        }
        else if (browser.ExitCode != 0 && !failed)
        {
            app.Report(new("chromium", $"Browser exited with code {browser.ExitCode} during shutdown."));
            Environment.ExitCode = 1;
        }
        Task.WaitAll([reader, writer], TimeSpan.FromSeconds(2));
        if (Diagnostics.Enabled)
            Console.WriteLine($"Sharpite Chromium shutdown in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms, cleanup acknowledged: {shutdown.Finalizing}, exit code: {browser.ExitCode}");
        browser.Dispose();
    }
}
