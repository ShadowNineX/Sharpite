using System.Threading.Channels;

namespace Sharpite.Cli;

/// <summary>Coalesces editor saves and rename events while a build is in flight.</summary>
internal sealed class SourceWatcher : IDisposable
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly string _project;
    private readonly string[] _extraDirectories;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Channel<string> _changes = Channel.CreateBounded<string>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

    internal SourceWatcher(string root, IEnumerable<string>? extraDirectories = null)
    {
        _project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _extraDirectories = CollapseRoots((extraDirectories ?? []).Select(ValidateDirectory));
        try
        {
            foreach (var directory in CollapseRoots(_extraDirectories.Append(_project)))
                Start(directory);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Start(string directory)
    {
        var watcher = new FileSystemWatcher(directory) { IncludeSubdirectories = true };
        _watchers.Add(watcher);
        watcher.Changed += Changed;
        watcher.Renamed += Changed;
        watcher.Created += Changed;
        watcher.Deleted += Changed;
        watcher.Error += (_, e) =>
        {
            if (e.GetException() is InternalBufferOverflowException)
                _changes.Writer.TryWrite("the file watcher overflowed");
            else
                _changes.Writer.TryComplete(e.GetException());
        };
        watcher.EnableRaisingEvents = true;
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
        if (IsWatchedInput(e.FullPath, e.ChangeType)) _changes.Writer.TryWrite($"{Path.GetRelativePath(_project, e.FullPath)} changed");
        else if (e is RenamedEventArgs renamed && IsWatchedInput(renamed.OldFullPath, e.ChangeType))
            _changes.Writer.TryWrite($"{Path.GetRelativePath(_project, renamed.OldFullPath)} was renamed");
    }

    private bool IsWatchedInput(string path, WatcherChangeTypes change)
    {
        var inProject = Contains(_project, path);
        if (inProject && IsGeneratedPath(Path.GetRelativePath(_project, path))) return false;
        var extra = Array.Find(_extraDirectories, directory => Contains(directory, path));
        if (extra is not null)
        {
            return !IsGeneratedPath(Path.GetRelativePath(extra, path)) &&
                HasPlainComponents(path, allowMissing: true) &&
                (change != WatcherChangeTypes.Changed || !Directory.Exists(path));
        }
        return inProject && IsSource(path);
    }

    private static bool IsSource(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".razor" or ".csproj" or ".props" or ".targets" ||
        path.EndsWith(".razor.css", StringComparison.OrdinalIgnoreCase);

    private static bool IsGeneratedPath(string path) =>
        path.Split(Path.DirectorySeparatorChar).Any(part =>
            part.ToLowerInvariant() is "bin" or "obj" or "node_modules" or "dist" or ".git" or "artifacts");

    private static string ValidateDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            throw new ArgumentException("SharpiteDevWatchDirectory requires a valid directory path.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!HasPlainComponents(directory, allowMissing: false) || !Directory.Exists(directory))
            throw new ArgumentException($"SharpiteDevWatchDirectory must be an existing directory without filesystem links: '{directory}'.");
        return directory;
    }

    private static bool HasPlainComponents(string path, bool allowMissing)
    {
        try
        {
            var current = Path.GetPathRoot(path)!;
            foreach (var part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Join(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }
        catch (FileNotFoundException) { return allowMissing; }
        catch (DirectoryNotFoundException) { return allowMissing; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string[] CollapseRoots(IEnumerable<string> directories)
    {
        List<string> roots = [];
        foreach (var directory in directories.OrderBy(path => path.Length).ThenBy(path => path, StringComparer.Ordinal))
        {
            if (!roots.Any(root => Contains(root, directory))) roots.Add(directory);
        }
        return [.. roots];
    }

    private static bool Contains(string root, string path) =>
        string.Equals(root, path, PathComparison) || path.StartsWith(root, PathComparison) &&
            (Path.EndsInDirectorySeparator(root) || path.Length > root.Length && path[root.Length] == Path.DirectorySeparatorChar);

    public void Dispose()
    {
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
    }
}
