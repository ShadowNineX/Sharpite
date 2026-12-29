using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Sharpite;

[ProviderAlias("SharpiteFile")]
internal sealed class FileLogProvider : DesktopLogProvider
{
    private static readonly byte[] NewLine = [10];
    private readonly Channel<DesktopLogEntry> entries = Channel.CreateBounded<DesktopLogEntry>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Task worker;

    internal FileLogProvider(string path, LogLevel minimum, long maxBytes, int archives) :
        this(path, new FileLogOptions { Minimum = minimum, MaxBytes = maxBytes, Archives = archives }) { }

    internal FileLogProvider(string path, FileLogOptions options) : base(options.Minimum) =>
        worker = Task.Run(() => WriteAsync(path, options));

    protected override void Publish(DesktopLogEntry entry) => entries.Writer.TryWrite(entry);

    private async Task WriteAsync(string path, FileLogOptions options)
    {
        FileStream? lease = null, stream = null;
        try
        {
            await foreach (var entry in entries.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                byte[]? bytes;
                try { bytes = Format(entry, options); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Console.Error.WriteLine("Sharpite could not process a local log record.");
                    continue;
                }
                if (bytes is null) continue;
                var size = bytes.Length + 1;
                if (size > options.MaxBytes) continue;
                var rotateOnOpen = false;
                if (stream is null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    lease = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    stream = Open(FileMode.Append);
                    rotateOnOpen = options.OpenStrategy == FileLogOpenStrategy.Rotate && stream.Length > 0;
                }
                if (rotateOnOpen || stream.Length > options.MaxBytes - size)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    stream = null;
                    if (options.Rotation == FileLogRotation.Numbered && options.Archives > 0)
                        Rotate(path, options.Archives);
                    else if (options.Rotation == FileLogRotation.KeepAll)
                        File.Move(path, FormattableString.Invariant($"{path}.{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffffff'Z'}-{Guid.NewGuid():N}"));
                    stream = Open(FileMode.Create);
                }
                await stream.WriteAsync(bytes).ConfigureAwait(false);
                await stream.WriteAsync(NewLine).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Report out of band so a failed log destination cannot log recursively.
            Console.Error.WriteLine("Sharpite could not write the configured local log file.");
        }
        finally
        {
            entries.Writer.TryComplete();
            while (entries.Reader.TryRead(out _)) { }
            try { if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false); }
            finally { if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false); }
        }

        FileStream Open(FileMode mode) => new(path, mode, FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous);
    }

    private static byte[]? Format(DesktopLogEntry entry, FileLogOptions options)
    {
        if (options.TimeZone == FileLogTimeZone.Local) entry = entry with { Timestamp = entry.Timestamp.ToLocalTime() };
        FileLogRecord? record = null;
        if (options.Filter is { } filter)
        {
            record = Snapshot(entry);
            if (!filter(record)) return null;
        }
        if (options.Format == FileLogFormat.JsonLines)
            return JsonSerializer.SerializeToUtf8Bytes(entry, DesktopJson.Default.DesktopLogEntry);
        var text = options.TextFormatter is { } formatter
            ? formatter(record ?? Snapshot(entry))
            : $"{entry.Timestamp.ToString("O", CultureInfo.InvariantCulture)} [{entry.Level}] {entry.Category}: {entry.Message}";
        if (text is null) throw new InvalidOperationException("Formatter returned null.");
        if (text.Length >= options.MaxBytes) return null;
        text = text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(text);
    }

    private static FileLogRecord Snapshot(DesktopLogEntry entry) =>
        new(entry.Timestamp, entry.Level, entry.Category, entry.EventId, entry.EventName, entry.Message,
            new ReadOnlyDictionary<string, string?>(entry.Fields.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)));

    private static void Rotate(string path, int archives)
    {
        for (int index = archives; index > 1; index--)
        {
            var previous = Archive(path, index - 1);
            if (File.Exists(previous)) File.Move(previous, Archive(path, index), overwrite: true);
        }
        File.Move(path, Archive(path, 1), overwrite: true);
    }

    private static string Archive(string path, int index) => FormattableString.Invariant($"{path}.{index}");

    public override void Dispose()
    {
        entries.Writer.TryComplete();
        worker.GetAwaiter().GetResult();
    }
}
