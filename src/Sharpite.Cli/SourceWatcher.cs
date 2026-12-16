using System.Threading.Channels;

namespace Sharpite.Cli;

/// <summary>Coalesces editor saves and rename events while a build is in flight.</summary>
internal sealed class SourceWatcher : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly Channel<string> _changes = Channel.CreateBounded<string>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

    internal SourceWatcher(string root)
    {
        _watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true };
        _watcher.Changed += Changed;
        _watcher.Renamed += Changed;
        _watcher.Created += Changed;
        _watcher.Deleted += Changed;
        _watcher.Error += (_, e) =>
        {
            if (e.GetException() is InternalBufferOverflowException)
                _changes.Writer.TryWrite("the file watcher overflowed");
            else
                _changes.Writer.TryComplete(e.GetException());
        };
        _watcher.EnableRaisingEvents = true;
    }

    internal async Task<string> NextAsync(CancellationToken token)
    {
        string path;
        try { path = await _changes.Reader.ReadAsync(token); }
        catch (ChannelClosedException ex)
        {
            throw new IOException("Source watcher stopped. Restart the command.", ex.InnerException);
        }
        while (true)
        {
            await Task.Delay(240, token);
            if (!_changes.Reader.TryRead(out var latest)) return path;
            path = latest;
        }
    }

    private void Changed(object sender, FileSystemEventArgs e)
    {
        if (IsSource(e.Name)) _changes.Writer.TryWrite($"{e.Name} changed");
        else if (e is RenamedEventArgs renamed && IsSource(renamed.OldName))
            _changes.Writer.TryWrite($"{renamed.OldName} was renamed");
    }

    private static bool IsSource(string? path) =>
        path is not null &&
        (Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".razor" or ".csproj" or ".props" or ".targets"
            || path.EndsWith(".razor.css", StringComparison.OrdinalIgnoreCase)) &&
        !path.Split(Path.DirectorySeparatorChar).Any(part =>
            part.ToLowerInvariant() is "bin" or "obj" or "node_modules" or "dist" or ".git" or "artifacts");

    public void Dispose() => _watcher.Dispose();
}
