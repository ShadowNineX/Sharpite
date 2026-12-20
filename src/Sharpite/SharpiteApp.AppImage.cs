using System.Runtime.Versioning;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    private readonly LinuxAppImage? appImage = OperatingSystem.IsLinux() && GetAppImageLaunch() is { } image
        ? LinuxAppImage.Capture(image.Path, image.Directory) : null;

    /// <summary>Gets the release target for an updatable Linux AppImage, or null for other launches.</summary>
    public string? AppImageUpdateTarget => OperatingSystem.IsLinux() ? appImage?.Target : null;

    /// <summary>Stages a verified AppImage for installation after app shutdown, then restarts the app.</summary>
    /// <param name="update">The authenticated release for this app and <see cref="AppImageUpdateTarget"/>.</param>
    /// <param name="progress">Receives the number of bytes downloaded, before final verification.</param>
    /// <param name="cancellationToken">Cancels staging before the restart is scheduled.</param>
    /// <returns>The path reserved for the previous AppImage after a successful update.</returns>
    /// <remarks>Call after the user accepts the update. Set the current semantic version with <see cref="SharpiteBuilder.Identity"/>.
    /// The replacement must report the signed app ID and version when its first window is ready or its tray-only host starts.
    /// If it fails to become ready, the host restores the previous image and reports the failure from <see cref="Run"/>.</remarks>
    [SupportedOSPlatform("linux")]
    public async Task<string> ApplyAppImageUpdateAsync(AppUpdate update, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
        var prepared = await StageAppImageUpdateAsync(update, progress, lifetime.Token).ConfigureAwait(false);
        return await ApplyPreparedUpdateAsync(prepared, lifetime.Token).ConfigureAwait(false);
    }

    [SupportedOSPlatform("linux")]
    private async Task<PreparedAppUpdate> StageAppImageUpdateAsync(AppUpdate update, IProgress<long>? progress,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!OperatingSystem.IsLinux() || appImage is not { } image)
            throw new PlatformNotSupportedException("In-place AppImage updates require a user-owned image in a user-owned installation directory.");
        if (!running || quitting) throw new InvalidOperationException("App is not running.");
        if (update.Updater.AppId != Info.Id || update.Updater.Target != image.Target ||
            UpdateVersion.Parse(update.Version).CompareTo(UpdateVersion.Parse(Info.Version)) <= 0)
            throw new ArgumentException("Expected a newer release for this app and its AppImage target.", nameof(update));

        var transaction = await AppImageUpdate.StageAsync(image, update, progress, token).ConfigureAwait(false);
        return new(transaction, transaction.BackupPath, () =>
        {
            var start = ReplacementStart(image.Path, image.Directory);
            return () => transaction.Relaunch(start, Info.Id, update.Version);
        }, transaction.Commit);
    }
}
