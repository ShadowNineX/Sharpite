using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Sharpite;

internal static partial class Native
{
    [LibraryImport(Library)] internal static partial int sp_chromium_mode();
    [LibraryImport(Library)] internal static partial nuint sp_chromium_parent(int id, out int width, out int height);
}

[JsonSerializable(typeof(ChromiumWindow))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class ChromiumJson : JsonSerializerContext;

internal sealed record ChromiumWindow(string Parent, int Width, int Height, string Url, string Profile, bool Remote, string[] Origins);

// Must match native/chromium/transport.hpp. Events 3 through 19 reuse the desktop ABI.
internal enum BrowserCommand
{
    Ready = 3, Message = 4, Committed = 11, Failed, Provisional, Lost = 19,
    Open = 100, Asset, Resize, Close, Send, Reload, Zoom, Back, Forward, Print, Inspect, Clear, History, Fatal
}

internal readonly record struct BrowserPacket(BrowserCommand Command, int WindowId, int Number, string Text, byte[] Data)
{
    internal const int MaxText = 4 * 1024 * 1024;
    internal const int MaxAsset = 64 * 1024 * 1024;
    private static void CheckLengths(int first, int second)
    {
        if (first is < 0 or > MaxText || second is < 0 or > MaxAsset)
            throw new InvalidDataException("Invalid Chromium message length.");
    }

    internal static BrowserPacket Read(BinaryReader reader)
    {
        var command = (BrowserCommand)reader.ReadInt32();
        var id = reader.ReadInt32();
        var number = reader.ReadInt32();
        var first = reader.ReadInt32();
        var second = reader.ReadInt32();
        CheckLengths(first, second);
        var text = new byte[first];
        var data = new byte[second];
        reader.BaseStream.ReadExactly(text);
        reader.BaseStream.ReadExactly(data);
        return new(command, id, number, Encoding.UTF8.GetString(text), data);
    }

    internal void Write(BinaryWriter writer)
    {
        var text = Encoding.UTF8.GetBytes(Text);
        CheckLengths(text.Length, Data.Length);
        writer.Write((int)Command);
        writer.Write(WindowId);
        writer.Write(Number);
        writer.Write(text.Length);
        writer.Write(Data.Length);
        writer.Write(text);
        writer.Write(Data);
        writer.Flush();
    }
}

internal sealed class ChromiumHost : IDisposable
{
    private readonly SharpiteApp app;
    private readonly Process browser;
    private readonly Channel<BrowserPacket> output = Channel.CreateBounded<BrowserPacket>(
        new BoundedChannelOptions(256) { SingleReader = true, SingleWriter = true });
    private readonly Dictionary<int, (int Width, int Height)> sizes = [];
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
            throw new InvalidOperationException("Missing the Sharpite Chromium runtime. Build with " +
                "SharpiteBundleChromium=true and set SharpiteChromiumRoot to the staged runtime folder.");
        if (Native.sp_chromium_mode() == 0)
            throw new PlatformNotSupportedException("Chromium cannot attach to this desktop. Linux requires X11 or XWayland.");
        return file;
    }

    internal ChromiumHost(SharpiteApp app, string path)
    {
        this.app = app;
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sharpite", SharpiteApp.StorageKey(app.Info.Id), "Chromium");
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
        browser = Process.Start(start) ?? throw new InvalidOperationException("Could not start Chromium.");
        reader = Task.Run(ReadLoop);
        writer = Task.Run(WriteLoop);
    }

    private async Task ReadLoop()
    {
        try
        {
            using var input = new BinaryReader(browser.StandardOutput.BaseStream);
            while (!disposing)
            {
                var packet = BrowserPacket.Read(input);
                // Bound the number of unprocessed messages even if the UI is in a modal dialog.
                await app.DispatchAsync(() => app.HandleBrowserPacket(packet)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) { Fail(ex); }
    }

    private async Task WriteLoop()
    {
        try
        {
            using var stream = new BinaryWriter(browser.StandardInput.BaseStream);
            await foreach (var packet in output.Reader.ReadAllAsync().ConfigureAwait(false))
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
        if (!output.Writer.TryWrite(new(command, id, value, text, data ?? [])))
            Fail(new IOException("The Chromium command queue is full."));
    }

    internal void Open(Window window, Uri uri, string script, string[] origins)
    {
        var parent = Native.sp_chromium_parent(window.Id, out var width, out var height);
        if (parent == 0) throw new InvalidOperationException("No Chromium parent window is available.");
        var options = new ChromiumWindow(parent.ToString(CultureInfo.InvariantCulture), width, height,
            uri.AbsoluteUri, window.ProfileKey, window.Options.Remote is not null, origins);
        var text = JsonSerializer.Serialize(options, ChromiumJson.Default.ChromiumWindow);
        var data = Encoding.UTF8.GetBytes(script);
        if (Encoding.UTF8.GetByteCount(text) > BrowserPacket.MaxText || data.Length > BrowserPacket.MaxAsset)
            throw new InvalidOperationException("The Chromium window configuration exceeds the transport limits.");
        var id = window.Id;
        sizes[id] = (width, height);
        opening.Add(id, new Timer(_ => app.Post(() =>
        {
            if (opening.ContainsKey(id)) Fail(new TimeoutException("Chromium did not attach within 30 seconds."));
        }), null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan));
        Send(BrowserCommand.Open, id, text: text, data: data);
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
            if (!OperatingSystem.IsLinux() || sizes.Count == 0) return false;
            foreach (var id in sizes.Keys) BeginClose(id);
        }
        deferredQuit = true;
        return true;
    }

    // X11 destroys child windows along with their parent. Keep GTK alive until
    // CEF has finished closing, otherwise OnBeforeClose never arrives.
    internal bool BeginClose(int id)
    {
        if (!OperatingSystem.IsLinux() || failed || !sizes.ContainsKey(id)) return false;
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
        if (closing.Remove(id, out var timer)) timer.Dispose();
        if (!sizes.Remove(id)) return;
        if (deferredQuit)
        {
            if (sizes.Count == 0) app.Quit();
        }
        else app.Post(() => Native.sp_close(id));
    }

    internal void Attached(int id, bool success = true)
    {
        if (!success) sizes.Remove(id);
        if (opening.Remove(id, out var timer)) timer.Dispose();
        if (deferredQuit && opening.Count == 0) app.Quit();
        else if (deferredClose.Remove(id)) app.Post(() => Native.sp_close(id));
    }

    internal void Resize(int id)
    {
        if (!sizes.TryGetValue(id, out var size) ||
            Native.sp_chromium_parent(id, out var width, out var height) == 0 ||
            width <= 0 || height <= 0 || size == (width, height)) return;
        sizes[id] = (width, height);
        Send(BrowserCommand.Resize, id, width, height.ToString(CultureInfo.InvariantCulture));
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
        disposing = true;
        CancelTimers();
        output.Writer.TryComplete();
        // Closing stdin requests an orderly close of every browser, then CefShutdown.
        if (!browser.WaitForExit(5000))
        {
            app.Report(new("chromium", "Browser shutdown timed out after five seconds. Terminating the helper."));
            browser.Kill(entireProcessTree: true);
            browser.WaitForExit();
            Environment.ExitCode = 1;
        }
        else if (browser.ExitCode != 0 && !failed)
        {
            app.Report(new("chromium", $"Browser exited with code {browser.ExitCode} during shutdown."));
            Environment.ExitCode = 1;
        }
        Task.WaitAll([reader, writer], TimeSpan.FromSeconds(2));
        browser.Dispose();
    }
}

public sealed partial class SharpiteApp
{
    internal ChromiumHost? Chromium { get; private set; }

    internal void HandleBrowserPacket(BrowserPacket packet)
    {
        var (command, id, number, text, data) = packet;
        if (Diagnostics.Enabled && command != BrowserCommand.Message)
            Console.WriteLine($"Sharpite Chromium {id} {command} {number}");
        switch (command)
        {
            case BrowserCommand.Open:
                Chromium!.Attached(id);
                break;
            case BrowserCommand.Close:
                Chromium!.Detached(id);
                break;
            case BrowserCommand.Asset:
                var asset = Asset.Missing;
                if (windows.TryGetValue(id, out var window) && Uri.TryCreate(text, UriKind.Absolute, out var uri))
                {
                    try { asset = window.Serve(uri); }
                    catch (Exception ex) { Report(new("asset", ex.Message, window.Name, ex)); }
                }
                if (asset.Bytes.Length > BrowserPacket.MaxAsset)
                {
                    Report(new("chromium", "A bundled resource exceeds the 64 MiB request limit.", window?.Name));
                    asset = Asset.Missing;
                }
                Chromium!.Send(BrowserCommand.Asset, id, number, asset.Status == 200 ? asset.Mime : "", asset.Bytes);
                break;
            case BrowserCommand.History:
                if (windows.TryGetValue(id, out var target)) target.SetBrowserHistory(number);
                break;
            case BrowserCommand.Ready or BrowserCommand.Message or BrowserCommand.Committed or
                BrowserCommand.Failed or BrowserCommand.Provisional or BrowserCommand.Lost:
                if (command == BrowserCommand.Failed) Chromium!.Attached(id, success: false);
                // Match the native OnEvent boundary. App callbacks can throw
                // without invalidating the browser transport or other windows.
                try { HandleEvent(id, (int)command, text, Encoding.UTF8.GetString(data)); }
                catch (Exception error)
                {
                    Report(new($"callback {(int)command}", error.Message, windows.GetValueOrDefault(id)?.Name, error));
                }
                break;
            default:
                throw new InvalidDataException(command == BrowserCommand.Fatal ? text : "Unexpected Chromium command.");
        }
    }
}
