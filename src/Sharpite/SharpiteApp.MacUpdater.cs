using System.Runtime.Versioning;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    private readonly string? macBundle = OperatingSystem.IsMacOS() ? MacBundleUpdate.Locate(Environment.ProcessPath) : null;

    /// <summary>Gets the release target for a running macOS app bundle, or null for other launches.</summary>
    public string? MacBundleUpdateTarget => OperatingSystem.IsMacOS() && macBundle is not null ? MacBundleUpdate.Target : null;

    /// <summary>Stages a signed macOS app bundle for atomic replacement after app shutdown.</summary>
    /// <param name="update">The authenticated release for this app and <see cref="MacBundleUpdateTarget"/>.</param>
    /// <param name="progress">Receives the number of bytes downloaded, before final verification.</param>
    /// <param name="cancellationToken">Cancels staging before the restart is scheduled.</param>
    /// <returns>The path reserved for the previous .app bundle after a successful update.</returns>
    /// <remarks>Call after the user accepts the update. The new bundle must match the installed app's signing requirement,
    /// bundle ID and signed release version. If the replacement fails to become ready, the host restores the previous bundle
    /// and reports the failure from <see cref="Run"/>.</remarks>
    [SupportedOSPlatform("macos")]
    public async Task<string> ApplyMacBundleUpdateAsync(AppUpdate update, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
        var prepared = await StageMacBundleUpdateAsync(update, progress, lifetime.Token).ConfigureAwait(false);
        return await ApplyPreparedUpdateAsync(prepared, lifetime.Token).ConfigureAwait(false);
    }

    [SupportedOSPlatform("macos")]
    private async Task<PreparedAppUpdate> StageMacBundleUpdateAsync(AppUpdate update, IProgress<long>? progress,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!OperatingSystem.IsMacOS() || macBundle is not { } bundle || MacBundleUpdateTarget is not { } target)
            throw new PlatformNotSupportedException("In-place macOS updates require a running .app bundle.");
        if (!running || quitting) throw new InvalidOperationException("App is not running.");
        if (update.Updater.AppId != Info.Id || update.Updater.Target != target ||
            UpdateVersion.Parse(update.Version).CompareTo(UpdateVersion.Parse(Info.Version)) <= 0)
            throw new ArgumentException("Expected a newer release for this app and its macOS bundle target.", nameof(update));

        var transaction = await MacBundleUpdate.StageAsync(bundle, Info, update, progress, token).ConfigureAwait(false);
        return new(transaction, transaction.BackupPath, () =>
        {
            var start = ReplacementStart(Environment.ProcessPath, null);
            return () => transaction.Relaunch(start, Info.Id, update.Version);
        }, transaction.Commit);
    }
}
