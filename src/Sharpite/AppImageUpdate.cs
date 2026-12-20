using System.Diagnostics;
using System.Runtime.Versioning;

namespace Sharpite;

[SupportedOSPlatform("linux")]
internal sealed class AppImageUpdate(LinuxAppImage image, FileStream lease, string staging) : IDisposable
{
    private LinuxFileStatus downloaded;
    private bool installed, accepted;
    private string PackagePath => Path.Combine(staging, "package.AppImage");
    internal string BackupPath => Path.Combine(staging, "previous.AppImage");

    internal static async Task<AppImageUpdate> StageAsync(LinuxAppImage image, AppUpdate update, IProgress<long>? progress,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        image.RequireUnchanged();
        var lease = new FileStream(image.Path, FileMode.Open, FileAccess.Read, FileShare.None);
        AppImageUpdate? transaction = null;
        try
        {
            LinuxFiles.LockImage(lease.SafeFileHandle);
            if (!LinuxFiles.TryRead(lease.SafeFileHandle, out var original) || !original.SameContents(image.File))
                throw new IOException("The AppImage changed before it could be locked for the update.");
            image.VerifyFormat(lease);
            var staging = Path.Combine(Path.GetDirectoryName(image.Path)!, $".sharpite-update-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            transaction = new AppImageUpdate(image, lease, staging);
            await update.Updater.DownloadAsync(update, transaction.PackagePath, progress, token).ConfigureAwait(false);
            using (var file = File.OpenRead(transaction.PackagePath)) image.VerifyFormat(file);
            File.SetUnixFileMode(transaction.PackagePath, original.Permissions);
            if (!LinuxFiles.TryRead(transaction.PackagePath, out transaction.downloaded))
                throw new IOException("Could not identify the staged AppImage.");
            return transaction;
        }
        catch
        {
            if (transaction is null) lease.Dispose();
            else transaction.Dispose();
            throw;
        }
    }

    internal void Commit()
    {
        image.RequireUnchanged();
        if (!LinuxFiles.TryRead(PackagePath, out var package) || !package.SameContents(downloaded))
            throw new IOException("The verified AppImage changed while awaiting installation.");
        File.CreateHardLink(BackupPath, image.Path);
        LinuxFiles.Replace(PackagePath, image.Path);
        installed = true;
    }

    internal void Relaunch(ProcessStartInfo start, string appId, string version)
    {
        UpdateReadiness.Relaunch(start, appId, version, Restore);
        accepted = true;
    }

    private void Restore()
    {
        if (!installed || accepted) return;
        if (!LinuxFiles.TryRead(image.Path, out var target) || !target.SameContents(downloaded))
            throw new IOException($"The installed AppImage changed during recovery. The previous AppImage is at '{BackupPath}'.");
        if (!LinuxFiles.TryRead(BackupPath, out var previous) || !previous.SameContents(image.File))
            throw new IOException($"The backup AppImage changed during recovery at '{BackupPath}'.");
        LinuxFiles.Replace(BackupPath, image.Path);
        installed = false;
    }

    public void Dispose()
    {
        try
        {
            Restore();
            File.Delete(PackagePath);
            if (!accepted)
            {
                File.Delete(BackupPath);
                Directory.Delete(staging);
            }
        }
        finally { lease.Dispose(); }
    }
}
