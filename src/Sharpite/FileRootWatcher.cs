using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Sharpite;

internal sealed record FileWatchOptions(bool Recursive = false, int DebounceMs = 0);

internal static class FileRootWatcher
{
    internal const int MaxTargets = 16;
    private const int Capacity = 128;

    internal static async IAsyncEnumerable<FileRootChange> Watch(FileRoot root, FileRootPath[] paths, FileWatchOptions options,
        [EnumeratorCancellation] CancellationToken token)
    {
        var scope = paths.Length == 1 ? paths[0].Relative : "";
        var changes = Channel.CreateBounded<FileRootChange>(new BoundedChannelOptions(Capacity) { SingleReader = true });
        var gate = new Lock();
        bool overflow = false;
        List<FileSystemWatcher> watchers = [];
        try
        {
            var targets = options.Recursive ? paths.Where(path => !paths.Any(other => Covers(other, path))) : paths;
            foreach (var group in targets.GroupBy(path => path.Directory ? path.Absolute : Path.GetDirectoryName(path.Absolute)!,
                FileRoot.PathComparer))
            {
                token.ThrowIfCancellationRequested();
                var directory = group.Key;
                if (!DesktopOpener.CheckPath(directory, directory)) throw new DirectoryNotFoundException();
                var withinDirectory = group.Any(path => path.Directory);
                var recursive = withinDirectory && options.Recursive;
                if (withinDirectory) root.CheckDirectoryAccess(group.First(path => path.Directory), recursive);
                if (recursive) FileRoot.CheckTree(directory, token);
                var files = withinDirectory ? null : group.Select(path => path.Relative).ToHashSet(FileRoot.PathComparer);
                var watcher = new FileSystemWatcher(directory)
                {
                    IncludeSubdirectories = recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                        NotifyFilters.Size | NotifyFilters.Attributes
                };
                watchers.Add(watcher);
                Attach(watcher, directory, files);
            }

            foreach (var watcher in watchers) watcher.EnableRaisingEvents = true;
            yield return new("ready", scope);

            List<FileRootChange> batch = [];
            var maxBatch = options.DebounceMs > 0 ? Capacity : 1;
            while (await changes.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                if (options.DebounceMs > 0) await Task.Delay(options.DebounceMs, token).ConfigureAwait(false);
                bool missed;
                lock (gate)
                {
                    batch.Clear();
                    missed = overflow;
                    overflow = false;
                    for (int i = 0; i < maxBatch && changes.Reader.TryRead(out var change); i++)
                        if (batch.Count == 0 || batch[^1] != change) batch.Add(change);
                }
                if (missed) yield return new("overflow", scope);
                foreach (var change in batch) yield return change;
            }
        }
        finally
        {
            foreach (var watcher in watchers) watcher.Dispose();
        }

        void Attach(FileSystemWatcher watcher, string directory, HashSet<string>? files)
        {
            watcher.Created += (_, args) => Changed("created", args.FullPath);
            watcher.Changed += (_, args) => Changed("changed", args.FullPath);
            watcher.Deleted += (_, args) => Changed("deleted", args.FullPath);
            watcher.Renamed += (_, args) =>
            {
                var current = Visible(args.FullPath);
                var previous = Visible(args.OldFullPath);
                if (current is not null) Publish(previous is null ? new("changed", current) : new("renamed", current, previous));
                else if (previous is not null) Publish(new("deleted", previous));
            };
            watcher.Error += (_, args) =>
            {
                if (args.GetException() is InternalBufferOverflowException) Publish(new("overflow", scope));
                else changes.Writer.TryComplete(new IOException("The filesystem watcher stopped.", args.GetException()));
            };

            void Changed(string kind, string absolute)
            {
                if (Visible(absolute) is { } relative) Publish(new(kind, relative));
            }

            string? Visible(string absolute)
            {
                if (token.IsCancellationRequested) return null;
                try
                {
                    if (!DesktopOpener.CheckPath(directory, directory))
                    {
                        changes.Writer.TryComplete(new DirectoryNotFoundException("The watched directory no longer exists."));
                        return null;
                    }
                    var target = root.Resolve(root.RelativeToRoot(absolute), allowRoot: true);
                    return files is null || (!target.Directory && files.Contains(target.Relative)) ? target.Relative : null;
                }
                catch (Exception ex) when (ex is FileRootAccessException or OpenerAccessException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    return null;
                }
            }
        }

        void Publish(FileRootChange change)
        {
            lock (gate)
                if (!changes.Writer.TryWrite(change)) overflow = true;
        }
    }

    private static bool Covers(FileRootPath directory, FileRootPath target) =>
        directory.Directory && !FileRoot.PathComparer.Equals(directory.Relative, target.Relative) &&
        (directory.Relative.Length == 0 || target.Relative.StartsWith(directory.Relative + "/",
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
}
