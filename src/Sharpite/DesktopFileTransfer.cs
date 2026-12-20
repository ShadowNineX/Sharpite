using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Sharpite;

/// <summary>File transfer operations available to a local document.</summary>
[Flags]
public enum FileTransferAccess
{
    /// <summary>No file transfer operations.</summary>
    None = 0,
    /// <summary>Send a readable file to a permitted HTTP destination.</summary>
    Upload = 1,
    /// <summary>Save a permitted HTTP response to a writable file.</summary>
    Download = 2
}

public sealed partial class WindowOptions
{
    internal FileTransferAccess TransferAccess { get; private set; }

    /// <summary>Enables file transfers within this window's existing HTTP and filesystem scopes.</summary>
    /// <param name="access">The transfer directions to add to the grant.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowFileTransfers(FileTransferAccess access)
    {
        if (access == FileTransferAccess.None || (access & ~(FileTransferAccess.Upload | FileTransferAccess.Download)) != 0)
            throw new ArgumentOutOfRangeException(nameof(access));
        TransferAccess |= access;
        return this;
    }
}

internal sealed record DesktopFileTransferOptions(string Url, string? Method, string[][] Headers, string Redirect,
    string? Body, bool Replace);
internal sealed record DesktopFileTransferProgress(long Transferred, long? Total, int Delta, double BytesPerSecond, int Attempt);
internal sealed record DesktopFileTransferResult(int Status, string Url, long Bytes, string? Charset = null);

internal static class DesktopFileTransfer
{
    internal static async Task Upload(DesktopHttpRequest request, DesktopHttpRule[] rules, FileRootPath source,
        ChannelWriter<BindingValue> events, CancellationToken token)
    {
        await using var file = FileRoot.OpenFile(source, FileAccess.Read, FileCreateMode.Existing, sequential: true);
        var length = Window.FilePosition(file.Length);
        var attempt = 0;
        using var exchange = await DesktopHttp.OpenAsync(request,
            () => new UploadContent(file, length, ++attempt, events, token), rules, token).ConfigureAwait(false);
        exchange.Response.EnsureSuccessStatusCode();
        var result = new DesktopFileTransferResult(exchange.Head.Status, exchange.Head.Url, length,
            exchange.Response.Content.Headers.ContentType?.CharSet?.Trim('"'));
        await ReportResult(events, result, token).ConfigureAwait(false);
        if (!exchange.Head.HasBody) return;

        await using var response = await exchange.Response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        while (true)
        {
            var chunk = new byte[FileRoot.ChunkSize];
            var n = await response.ReadAsync(chunk, token).ConfigureAwait(false);
            if (n == 0) return;
            await events.WriteAsync(new(default, new BinaryResult(chunk.AsMemory(0, n))), token).ConfigureAwait(false);
        }
    }

    internal static async Task Download(DesktopHttpRequest request, DesktopHttpRule[] rules, string? body,
        Func<Stream, CancellationToken, Task> commit, ChannelWriter<BindingValue> events, CancellationToken token)
    {
        var requestBody = body is null ? null : Encoding.UTF8.GetBytes(body);
        using var exchange = await DesktopHttp.OpenAsync(request,
            requestBody is null ? null : () => new ReadOnlyMemoryContent(requestBody), rules, token).ConfigureAwait(false);
        exchange.Response.EnsureSuccessStatusCode();

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var path = Path.Join(Path.GetTempPath(), ".sharpite-transfer-" + Guid.NewGuid().ToString("N"));
        await using var spool = new FileStream(path, options);
        long length = 0;
        if (exchange.Head.HasBody)
        {
            var total = exchange.Response.Content.Headers.ContentLength;
            if (total.HasValue) Window.FilePosition(total.Value);
            var started = Stopwatch.GetTimestamp();
            await using var response = await exchange.Response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[FileRoot.ChunkSize];
            while (await response.ReadAsync(buffer, token).ConfigureAwait(false) is var n and > 0)
            {
                length = Window.FilePosition(length + n);
                await spool.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                await ReportProgress(events, length, total, n, started, 1, token).ConfigureAwait(false);
            }
        }
        spool.Position = 0;
        await commit(spool, token).ConfigureAwait(false);
        await ReportResult(events, new(exchange.Head.Status, exchange.Head.Url, length), token).ConfigureAwait(false);
    }

    private static ValueTask ReportProgress(ChannelWriter<BindingValue> events, long transferred, long? total,
        int delta, long started, int attempt, CancellationToken token)
    {
        var rate = transferred / Math.Max(0.001, Stopwatch.GetElapsedTime(started).TotalSeconds);
        return events.WriteAsync(new(JsonSerializer.SerializeToElement(
            new DesktopFileTransferProgress(transferred, total, delta, rate, attempt), DesktopJson.Default.DesktopFileTransferProgress)), token);
    }

    private static ValueTask ReportResult(ChannelWriter<BindingValue> events, DesktopFileTransferResult result,
        CancellationToken token) =>
        events.WriteAsync(new(JsonSerializer.SerializeToElement(result, DesktopJson.Default.DesktopFileTransferResult)), token);

    private sealed class UploadContent(FileStream file, long length, int attempt, ChannelWriter<BindingValue> events,
        CancellationToken stopping) : HttpContent
    {
        protected override bool TryComputeLength(out long contentLength)
        {
            contentLength = length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, stopping);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            FileRoot.Seek(file, 0);
            var buffer = new byte[FileRoot.ChunkSize];
            var started = Stopwatch.GetTimestamp();
            long sent = 0;
            while (sent < length)
            {
                var target = buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - sent));
                var n = await file.ReadAsync(target, token).ConfigureAwait(false);
                if (n == 0)
                    throw new EndOfStreamException($"Upload attempt {attempt} ended after {sent} of {length} bytes.");
                await stream.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                sent += n;
                await ReportProgress(events, sent, length, n, started, attempt, token).ConfigureAwait(false);
            }
        }
    }
}
