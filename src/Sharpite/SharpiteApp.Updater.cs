namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal DesktopUpdateOptions? UpdateFeed { get; private set; }
    internal TimeSpan? UpdateCheckInterval { get; private set; }

    /// <summary>Enables the desktop updater for supported application packages.</summary>
    /// <param name="publisherPublicKeyPem">The pinned publisher public key in PEM format.</param>
    /// <param name="feed">Returns the HTTPS signed manifest URI for the current package target.</param>
    /// <param name="windowsInstaller">The update package format used to distribute the Windows application.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseUpdateFeed(string publisherPublicKeyPem, Func<string, Uri> feed,
        WindowsInstallerKind windowsInstaller = WindowsInstallerKind.Exe)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publisherPublicKeyPem);
        ArgumentNullException.ThrowIfNull(feed);
        WindowsInstallerUpdate.Format(windowsInstaller);
        UpdateFeed = new((app, target) => new(app.Id, target, app.Version, feed(target), publisherPublicKeyPem), windowsInstaller);
        return this;
    }

    /// <summary>Enables the desktop updater with ordered release discovery sources.</summary>
    /// <param name="publisherPublicKeyPem">The pinned publisher public key in PEM format.</param>
    /// <param name="sources">The discovery sources to try in preference order.</param>
    /// <param name="windowsInstaller">The update package format used to distribute the Windows application.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseUpdateSources(string publisherPublicKeyPem, IEnumerable<UpdateSource> sources,
        WindowsInstallerKind windowsInstaller = WindowsInstallerKind.Exe)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publisherPublicKeyPem);
        var copy = UpdateSource.Snapshot(sources);
        WindowsInstallerUpdate.Format(windowsInstaller);
        UpdateFeed = new((app, target) => AppUpdater.FromSources(app.Id, target, app.Version, copy, publisherPublicKeyPem), windowsInstaller);
        return this;
    }

    /// <summary>Periodically checks the configured feed and opens the updater when a new release is found.</summary>
    /// <param name="interval">The time between checks, including the delay before the first check.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Use with <see cref="UseUpdateFeed"/>. Download and installation require confirmation in the updater window.</remarks>
    public SharpiteBuilder ScheduleUpdateChecks(TimeSpan interval)
    {
        // PeriodicTimer requires at least one millisecond and uses a 32-bit millisecond period.
        if (interval.TotalMilliseconds is < 1 or > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(interval));
        UpdateCheckInterval = interval;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    private PreparedAppUpdate? pendingUpdate;
    internal DesktopUpdater? Updater { get; }

    private DesktopUpdater? CreateDesktopUpdater(DesktopUpdateOptions? options)
    {
        if (options is null) return null;
        if (OperatingSystem.IsLinux() && AppImageUpdateTarget is { } linuxTarget)
            return new(Create(linuxTarget), StageAppImageUpdateAsync);
        if (OperatingSystem.IsMacOS() && MacBundleUpdateTarget is { } macTarget)
            return new(Create(macTarget), StageMacBundleUpdateAsync);
        if (OperatingSystem.IsWindows() && GetWindowsInstallerUpdateTarget(options.WindowsInstaller) is { } windowsTarget)
            return new(Create(windowsTarget),
                (release, progress, token) => StageWindowsInstallerUpdateAsync(release, options.WindowsInstaller, progress, token));
        return null;

        AppUpdater Create(string target) => options.CreateUpdater(Info, target);
    }

    internal void SchedulePreparedUpdate(PreparedAppUpdate prepared)
    {
        if (!running || quitting) throw new InvalidOperationException("App is not running.");
        if (restart is not null || requestedExitCode.HasValue)
            throw new InvalidOperationException("An application exit or restart is already scheduled.");
        restart = prepared.CreateRestart();
        pendingUpdate = prepared;
        ForceQuit();
    }

    private async Task<string> ApplyPreparedUpdateAsync(PreparedAppUpdate prepared, CancellationToken token)
    {
        var scheduled = false;
        try
        {
            await DispatchAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                SchedulePreparedUpdate(prepared);
                scheduled = true;
            }).ConfigureAwait(false);
            return prepared.ResultPath;
        }
        finally
        {
            if (!scheduled) prepared.Dispose();
        }
    }
}

internal sealed record DesktopUpdateOptions(Func<AppInfo, string, AppUpdater> CreateUpdater, WindowsInstallerKind WindowsInstaller);

internal sealed class PreparedAppUpdate(IDisposable transaction, string resultPath, Func<Action> createRestart,
    Action? commit = null, Action? released = null) : IDisposable
{
    private int disposed;
    internal string ResultPath { get; } = resultPath;
    internal Action CreateRestart() => createRestart();
    internal void Commit() => commit?.Invoke();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { transaction.Dispose(); }
        finally { released?.Invoke(); }
    }
}
