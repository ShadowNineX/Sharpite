using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Specifies the type of package carried by a signed Windows update feed.</summary>
public enum WindowsInstallerKind
{
    /// <summary>A self-contained Windows Installer package.</summary>
    Msi,
    /// <summary>A setup executable such as an NSIS installer.</summary>
    Exe,
    /// <summary>A portable published executable that replaces the running application in place.</summary>
    Portable
}

internal sealed class WindowsInstallerUpdate(DirectoryInfo directory, WindowsInstallerKind kind, string digest) : IDisposable
{
    internal const string ResourceName = "Sharpite.WindowsUpdateHost";
    private string Helper => Path.Combine(directory.FullName, "sharpite_update.exe");
    private string Package => Path.Combine(directory.FullName, kind == WindowsInstallerKind.Msi ? "package.msi" : "package.exe");
    internal string ResultPath => Path.Combine(directory.FullName, "result.json");
    private bool handedOff;

    internal static string Format(WindowsInstallerKind kind) => kind switch
    {
        WindowsInstallerKind.Msi => "msi",
        WindowsInstallerKind.Exe => "exe",
        WindowsInstallerKind.Portable => "portable",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static string? Target(WindowsInstallerKind kind, Architecture architecture)
    {
        var format = Format(kind);
        return architecture switch
        {
            Architecture.X86 => $"win-x86-{format}",
            Architecture.X64 => $"win-x64-{format}",
            Architecture.Arm64 => $"win-arm64-{format}",
            _ => null
        };
    }

    internal static Machine PortableMachine(Architecture architecture) => architecture switch
    {
        Architecture.X86 => Machine.I386,
        Architecture.X64 => Machine.Amd64,
        Architecture.Arm64 => Machine.Arm64,
        _ => Machine.Unknown
    };

    internal static void RejectMachineTarget(string target)
    {
        if (target is "win-x86-machine-msi" or "win-x64-machine-msi" or "win-arm64-machine-msi" or
            "win-x86-machine-exe" or "win-x64-machine-exe" or "win-arm64-machine-exe")
            throw new PlatformNotSupportedException("Machine-wide Windows updates require a protected installer handoff.");
    }

    internal static async Task<WindowsInstallerUpdate> StageAsync(AppUpdate release, WindowsInstallerKind kind,
        IProgress<long>? progress, CancellationToken token, string? portablePath = null)
    {
        RejectMachineTarget(release.Updater.Target);
        using var helper = Assembly.GetEntryAssembly()?.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("Enable SharpiteWindowsUpdater when publishing the Windows app.");
        var staging = portablePath is null ? Directory.CreateTempSubdirectory("sharpite-win-update-")
            : Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(portablePath)!, $".sharpite-win-update-{Guid.NewGuid():N}"));
        var transaction = new WindowsInstallerUpdate(staging, kind, Convert.ToHexString(release.Hash));
        try
        {
            await release.Updater.DownloadAsync(release, transaction.Package, progress, token).ConfigureAwait(false);
            VerifyFormat(transaction.Package, kind);
            await using var executable = new FileStream(transaction.Helper, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await helper.CopyToAsync(executable, token).ConfigureAwait(false);
            return transaction;
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
    }

    internal static void VerifyFormat(string path, WindowsInstallerKind kind)
    {
        using var file = File.OpenRead(path);
        if (kind == WindowsInstallerKind.Msi)
        {
            Span<byte> header = stackalloc byte[8];
            ReadOnlySpan<byte> compoundFile = [0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1];
            if (file.ReadAtLeast(header, header.Length, false) != header.Length || !header.SequenceEqual(compoundFile))
                throw new InvalidDataException("A Windows Installer update must be an MSI package.");
            return;
        }

        using var image = new PEReader(file);
        var headerInfo = image.PEHeaders;
        var machine = headerInfo.CoffHeader.Machine;
        if (headerInfo.PEHeader is null || headerInfo.CoffHeader.Characteristics.HasFlag(Characteristics.Dll) ||
            machine is not (Machine.I386 or Machine.Amd64 or Machine.Arm64))
            throw new InvalidDataException("A Windows executable update must be a supported PE executable.");
        if (kind == WindowsInstallerKind.Portable && machine != PortableMachine(RuntimeInformation.ProcessArchitecture))
            throw new InvalidDataException("The portable update must match the installed application's architecture.");
    }

    internal void Handoff(ProcessStartInfo replacement, string appId, string version, WindowsPortableImage? portableImage)
    {
        using var parent = Process.GetCurrentProcess();
        var start = new ProcessStartInfo(Helper) { UseShellExecute = false, WorkingDirectory = directory.FullName };
        start.ArgumentList.Add(Format(kind));
        start.ArgumentList.Add(parent.Id.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(parent.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(digest);
        start.ArgumentList.Add(SharpiteApp.StorageKey(appId));
        start.ArgumentList.Add(replacement.FileName);
        start.ArgumentList.Add(replacement.WorkingDirectory);
        if (portableImage is not null)
        {
            start.ArgumentList.Add(appId);
            start.ArgumentList.Add(version);
            start.ArgumentList.Add(portableImage.Volume.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(portableImage.FileId.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(portableImage.LastWrite.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(portableImage.Length.ToString(CultureInfo.InvariantCulture));
        }
        foreach (var argument in replacement.ArgumentList) start.ArgumentList.Add(argument);

        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Windows update helper.");
        var ready = Path.Combine(directory.FullName, "ready");
        try
        {
            var elapsed = Stopwatch.StartNew();
            while (!File.Exists(ready))
            {
                if (child.WaitForExit(20))
                {
                    var result = File.Exists(ResultPath) ? File.ReadAllText(ResultPath) : "No result was written.";
                    throw new InvalidOperationException($"The Windows update helper ended before accepting the handoff. {result}");
                }
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(5))
                    throw new TimeoutException("The Windows update helper did not accept the handoff.");
            }
            using (new FileStream(Path.Combine(directory.FullName, "apply"), FileMode.CreateNew)) { }
            handedOff = true;
        }
        finally
        {
            if (!handedOff && !child.HasExited)
            {
                try { child.Kill(); }
                catch (InvalidOperationException) when (child.HasExited) { }
                child.WaitForExit(5000);
            }
        }
    }

    public void Dispose()
    {
        if (handedOff) return;
        foreach (var path in new[] { Helper, Package, ResultPath, Path.Combine(directory.FullName, "ready"),
                     Path.Combine(directory.FullName, "apply"), Path.Combine(directory.FullName, "result.pending") })
            File.Delete(path);
        directory.Delete();
    }
}
