namespace Sharpite;

// The asset handler may claim bytes off the document dispatcher. Retirement,
// expiry, cancellation and claims share the same lock.
internal sealed class BinaryAssets(TimeProvider clock) : IDisposable
{
    internal const string Prefix = "/_sharpite/binary/";
    internal const int MaxValue = 16 * 1024 * 1024;
    internal const int MaxInline = 512 * 1024;
    private const int MaxRetained = 64 * 1024 * 1024;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private int retained;
    private bool closed;

    private sealed record Entry(long Call, string Name, byte[] Bytes, ITimer Deadline);

    internal string Stage(long call, string name, ReadOnlyMemory<byte> bytes)
    {
        lock (entries)
        {
            if (closed) throw new OperationCanceledException();
            if (bytes.Length > MaxValue || bytes.Length > MaxRetained - retained || entries.Count >= 64)
                throw new BinaryLimitException();
            var token = Guid.NewGuid().ToString("N");
            var copy = bytes.ToArray();
            var deadline = clock.CreateTimer(_ => Claim(token), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            entries.Add(token, new(call, name, copy, deadline));
            retained += copy.Length;
            deadline.Change(TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
            return token;
        }
    }

    internal Asset Claim(string token)
    {
        lock (entries)
        {
            var entry = Remove(token);
            return entry is null ? Asset.Missing : new(200, "application/octet-stream", entry.Bytes)
            {
                Headers = "Cache-Control: no-store\r\n"
            };
        }
    }

    internal void Discard(long call, string name)
    {
        lock (entries)
            foreach (var token in entries.Where(item => item.Value.Call == call && item.Value.Name == name)
                .Select(item => item.Key).ToArray()) Remove(token);
    }

    private Entry? Remove(string token)
    {
        if (!entries.Remove(token, out var entry)) return null;
        retained -= entry.Bytes.Length;
        entry.Deadline.Dispose();
        return entry;
    }

    public void Dispose()
    {
        lock (entries)
        {
            closed = true;
            foreach (var entry in entries.Values) entry.Deadline.Dispose();
            entries.Clear();
            retained = 0;
        }
    }
}

internal sealed class BinaryLimitException : Exception;
