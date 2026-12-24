using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    private int stagingWindowsUpdate;
    private readonly WindowsPortableImage? portableImage = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299) &&
        HasWindowsInstallerUpdater() ? WindowsPortableImage.Capture(Environment.ProcessPath) : null;

    /// <summary>Gets the signed feed target for an enabled Windows updater.</summary>
    /// <param name="kind">The package format used for this distribution.</param>
    /// <returns>The updater target, or null when this launch cannot apply the selected package.</returns>
    public string? GetWindowsInstallerUpdateTarget(WindowsInstallerKind kind)
    {
        var format = WindowsInstallerUpdate.Format(kind);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || !HasWindowsInstallerUpdater() || !IsUnpackaged()) return null;
        if (kind == WindowsInstallerKind.Portable && portableImage is null) return null;
        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => $"win-x64-{format}",
            Architecture.Arm64 => $"win-arm64-{format}",
            _ => null
        };
    }

    /// <summary>Stages a signed Windows update and hands it off after the application has shut down.</summary>
    /// <param name="release">The authenticated release for this app and <see cref="GetWindowsInstallerUpdateTarget"/>.</param>
    /// <param name="kind">The update package format used for this distribution.</param>
    /// <param name="progress">Receives the number of bytes downloaded, before final verification.</param>
    /// <param name="cancellationToken">Cancels staging before the install is scheduled.</param>
    /// <returns>The path reserved for the helper's update and restart result.</returns>
    /// <remarks>Call after the user accepts the release. Set the current semantic version with <see cref="SharpiteBuilder.Identity"/>.
    /// The helper waits for a successful process exit before running setup or replacing a portable executable.
    /// It launches the application from its original path with its original arguments and working directory.
    /// With <see cref="WindowsInstallerKind.Portable"/>, the helper restores the previous executable if startup fails.</remarks>
    [SupportedOSPlatform("windows")]
    public async Task<string> ApplyWindowsInstallerUpdateAsync(AppUpdate release, WindowsInstallerKind kind,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping);
        var prepared = await StageWindowsInstallerUpdateAsync(release, kind, progress, lifetime.Token).ConfigureAwait(false);
        return await ApplyPreparedUpdateAsync(prepared, lifetime.Token).ConfigureAwait(false);
    }

    private async Task<PreparedAppUpdate> StageWindowsInstallerUpdateAsync(AppUpdate release, WindowsInstallerKind kind,
        IProgress<long>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(release);
        var target = GetWindowsInstallerUpdateTarget(kind)
            ?? throw new PlatformNotSupportedException("Publish an unpackaged Windows apphost with SharpiteWindowsUpdater enabled.");
        if (!running || quitting) throw new InvalidOperationException("App is not running.");
        if (release.Updater.AppId != Info.Id || release.Updater.Target != target ||
            UpdateVersion.Parse(release.Version).CompareTo(UpdateVersion.Parse(Info.Version)) <= 0)
            throw new ArgumentException("Expected a newer release for this app and Windows package target.", nameof(release));
        if (Interlocked.CompareExchange(ref stagingWindowsUpdate, 1, 0) != 0)
            throw new InvalidOperationException("This application is already staging a Windows update.");

        try
        {
            var portable = kind == WindowsInstallerKind.Portable ? portableImage : null;
            var installer = await WindowsInstallerUpdate.StageAsync(release, kind, progress, token, portable?.Path).ConfigureAwait(false);
            return new(installer, installer.ResultPath, () =>
            {
                var start = ReplacementStart(Environment.ProcessPath, null);
                return () => installer.Handoff(start, Info.Id, release.Version, portable);
            }, released: () => Interlocked.Exchange(ref stagingWindowsUpdate, 0));
        }
        catch
        {
            Interlocked.Exchange(ref stagingWindowsUpdate, 0);
            throw;
        }
    }

    private static bool HasWindowsInstallerUpdater() => Environment.ProcessPath is { } path &&
        !string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase) &&
        Assembly.GetEntryAssembly()?.GetManifestResourceInfo(WindowsInstallerUpdate.ResourceName) is not null;

    [SupportedOSPlatform("windows10.0")]
    // Win32 package identity query uses a stack-local uint length pointer.
    private static unsafe bool IsUnpackaged() // sonda-ignore: cs/unsafe-code
    {
        uint length = 0;
        return (uint)PInvoke.GetCurrentPackageFullName(&length, default) == 15700; // APPMODEL_ERROR_NO_PACKAGE
    }
}
