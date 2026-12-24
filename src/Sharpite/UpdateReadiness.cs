using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace Sharpite;

internal static class UpdateReadiness
{
    private const string ShortAppImageHandoff = "short:";
    private const string AppImagePipePrefix = "sharpite-image-";
    private static string Variable => OperatingSystem.IsWindows() ? "SHARPITE_WINDOWS_UPDATE_READY" :
        OperatingSystem.IsMacOS() ? "SHARPITE_MAC_UPDATE_READY" : "SHARPITE_APPIMAGE_UPDATE_READY";
    private static byte[] Message(string id, string version) => Encoding.UTF8.GetBytes($"{id}\n{version}");

    // Keep the original AppImage handoff when it fits the .NET Unix pipe path.
    // A long TMPDIR needs a short absolute name without changing the new app's environment.
    internal static string AppImageHandoff(string id, string temporaryDirectory) =>
        Encoding.UTF8.GetByteCount(Path.Combine(temporaryDirectory, "CoreFxPipe_" + AppImagePipePrefix + id)) < 108
            ? id : ShortAppImageHandoff + id;

    private static string? PipeName(string handoff)
    {
        if (OperatingSystem.IsWindows())
            return Guid.TryParseExact(handoff, "N", out _) ? "sharpite-win-" + handoff : null;
        if (OperatingSystem.IsMacOS())
            // Random GUID socket name; server/client enforce CurrentUserOnly, not an ordinary temporary file.
            return Guid.TryParseExact(handoff, "N", out _) ? "/tmp/sharpite-up-" + handoff : null; // sonda-ignore: cs/public-tmp
        if (handoff.StartsWith(ShortAppImageHandoff, StringComparison.Ordinal))
        {
            var id = handoff[ShortAppImageHandoff.Length..];
            // Random GUID socket name; server/client enforce CurrentUserOnly, not an ordinary temporary file.
            return Guid.TryParseExact(id, "N", out _) ? "/tmp/sharpite-image-" + id : null; // sonda-ignore: cs/public-tmp
        }
        return Guid.TryParseExact(handoff, "N", out _) ? AppImagePipePrefix + handoff : null;
    }

    internal static string? TakeHandoff()
    {
        var id = Environment.GetEnvironmentVariable(Variable);
        if (id is null) return null;
        Environment.SetEnvironmentVariable(Variable, null);
        return PipeName(id);
    }

    internal static void Acknowledge(string pipeName, AppInfo app)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
        pipe.Connect(2000);
        pipe.Write(Message(app.Id, app.Version));
    }

    internal static void Relaunch(ProcessStartInfo start, string appId, string version, Action restore)
    {
        var id = Guid.NewGuid().ToString("N");
        var handoff = OperatingSystem.IsMacOS() ? id : AppImageHandoff(id, Path.GetTempPath());
        Process? process = null;
        try
        {
            using var pipe = new NamedPipeServerStream(PipeName(handoff)!, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            start.Environment[Variable] = handoff;
            process = Start(start);
            WaitUntilReadyAsync(process, pipe, Message(appId, version)).GetAwaiter().GetResult();
        }
        catch (Exception startupFailure)
        {
            start.Environment.Remove(Variable);
            try
            {
                if (process is not null && !process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    if (!process.WaitForExit(5000)) throw new TimeoutException("The replacement process did not exit.");
                }
                restore();
                using var original = Start(start);
            }
            catch (Exception recoveryFailure)
            {
                throw new AggregateException($"The update failed and could not relaunch the previous app at '{start.FileName}'.",
                    startupFailure, recoveryFailure);
            }
            var package = OperatingSystem.IsMacOS() ? "macOS app bundle" : "AppImage";
            throw new InvalidOperationException($"The update did not become ready. Sharpite restored and relaunched the previous {package}.",
                startupFailure);
        }
        finally { process?.Dispose(); }
    }

    private static Process Start(ProcessStartInfo start) =>
        Process.Start(start) ?? throw new InvalidOperationException("Could not relaunch the app.");

    private static async Task WaitUntilReadyAsync(Process process, NamedPipeServerStream pipe, byte[] expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ready = ReceiveAsync(pipe, expected, limit.Token);
        var exited = process.WaitForExitAsync(limit.Token);
        try
        {
            await Task.WhenAny(ready, exited).ConfigureAwait(false);
            if (exited.IsCompletedSuccessfully)
            {
                try { await ready.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (TimeoutException ex)
                {
                    throw new InvalidOperationException($"The replacement exited with code {process.ExitCode} before reporting readiness.", ex);
                }
            }
            else await ready.ConfigureAwait(false);
        }
        finally { await limit.CancelAsync().ConfigureAwait(false); }
    }

    private static async Task ReceiveAsync(NamedPipeServerStream pipe, byte[] expected, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
        var message = new byte[expected.Length + 1];
        var length = await pipe.ReadAtLeastAsync(message, message.Length, false, token).ConfigureAwait(false);
        if (!message.AsSpan(0, length).SequenceEqual(expected))
            throw new InvalidDataException("The replacement reported an unexpected app ID or version.");
    }
}
