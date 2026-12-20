namespace Sharpite;

internal sealed record DesktopUpdater(AppUpdater Feed,
    Func<AppUpdate, IProgress<long>?, CancellationToken, Task<PreparedAppUpdate>> Stage);
internal sealed record DesktopUpdateRelease(string Id, string Version, string? Notes, long Size);
internal sealed record DesktopUpdateProgress(string Id, long Received, long Total);

// The document waits for all its invocations before disposing this session.
internal sealed class DesktopUpdateSession : IDisposable
{
    private readonly SemaphoreSlim operation = new(1, 1);
    private (DesktopUpdateRelease Info, AppUpdate Release)? candidate;
    private PreparedAppUpdate? prepared;

    internal async Task<DesktopUpdateRelease?> CheckAsync(DesktopUpdater updater, CancellationToken token, AppUpdate? authenticated = null)
    {
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var release = authenticated ?? await updater.Feed.CheckAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (release is { Size: > 9_007_199_254_740_991 })
                throw new InvalidDataException("The update size exceeds the desktop bridge limit.");
            Clear();
            if (release is null) return null;
            var info = new DesktopUpdateRelease(Guid.NewGuid().ToString("N"), release.Version, release.Notes, release.Size);
            candidate = (info, release);
            return info;
        }
        finally { operation.Release(); }
    }

    internal async Task DownloadAsync(DesktopUpdater updater, string id, Action<DesktopUpdateProgress> publish,
        CancellationToken token)
    {
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var (info, release) = Find(id);
            if (prepared is not null) return;
            var progress = new DownloadProgress(info, publish);
            var staged = await updater.Stage(release, progress, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                staged.Dispose();
                token.ThrowIfCancellationRequested();
            }
            prepared = staged;
        }
        finally { operation.Release(); }
    }

    internal async Task InstallAsync(string id, Func<Action, Task> dispatch, Action<PreparedAppUpdate> schedule,
        CancellationToken token)
    {
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Find(id);
            if (prepared is not { } staged) throw new InvalidOperationException("Download the update before installing it.");
            await dispatch(() =>
            {
                token.ThrowIfCancellationRequested();
                schedule(staged);
                prepared = null;
                candidate = null;
            }).ConfigureAwait(false);
        }
        finally { operation.Release(); }
    }

    internal async Task DiscardAsync(string id, CancellationToken token)
    {
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            Find(id);
            Clear();
        }
        finally { operation.Release(); }
    }

    private (DesktopUpdateRelease Info, AppUpdate Release) Find(string id) =>
        candidate is { } match && match.Info.Id == id ? match
            : throw new ArgumentException("Expected a release from this document's latest update check.", nameof(id));

    private void Clear()
    {
        candidate = null;
        var staged = prepared;
        prepared = null;
        staged?.Dispose();
    }

    public void Dispose()
    {
        try { Clear(); }
        finally { operation.Dispose(); }
    }

    private sealed class DownloadProgress(DesktopUpdateRelease info, Action<DesktopUpdateProgress> publish) : IProgress<long>
    {
        private long previous;

        public void Report(long value)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (previous != 0 && value != info.Size &&
                System.Diagnostics.Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromMilliseconds(100)) return;
            previous = now;
            publish(new(info.Id, value, info.Size));
        }
    }
}
