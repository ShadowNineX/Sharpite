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

    internal FileLogProvider(string path, LogLevel minimum, long maxBytes, int archives) : base(minimum) =>
        worker = Task.Run(() => WriteAsync(path, maxBytes, archives));

    protected override void Publish(DesktopLogEntry entry) => entries.Writer.TryWrite(entry);

    private async Task WriteAsync(string path, long maxBytes, int archives)
    {
        FileStream? lease = null, stream = null;
        try
        {
            await foreach (var entry in entries.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, DesktopJson.Default.DesktopLogEntry);
                var size = bytes.Length + 1;
                if (size > maxBytes) continue;
                if (stream is null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    lease = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    stream = Open(FileMode.Append);
                }
                if (stream.Length > maxBytes - size)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    stream = null;
                    if (archives > 0) Rotate(path, archives);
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
