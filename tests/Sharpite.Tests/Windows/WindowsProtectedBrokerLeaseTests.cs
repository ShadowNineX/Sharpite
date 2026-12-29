using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies Windows broker file protection without launching a process.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProtectedBrokerLeaseTests
{
    /// <summary>A machine-owned path rejects nonprivileged write, delete, reparse and ACL rights.</summary>
    [Fact]
    public void AllowsRootSiblingCreationOnlyOutsideProtectedAncestry()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string prefix = "O:BAG:SYD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;BU)";
        var siblingCreation = new RawSecurityDescriptor(prefix + "(A;;0x6;;;AU)");
        WindowsProtectedBrokerLease.RequireProtectedDescriptor(siblingCreation, volumeRoot: true);
        Assert.Throws<InvalidDataException>(() => WindowsProtectedBrokerLease.RequireProtectedDescriptor(siblingCreation, volumeRoot: false));

        foreach (var rights in new[] { "0x10", "0x40", "0x100", "SD", "WD", "WO", "GW", "GA" })
        {
            var mutation = new RawSecurityDescriptor(prefix + $"(A;;{rights};;;AU)");
            Assert.Throws<InvalidDataException>(() => WindowsProtectedBrokerLease.RequireProtectedDescriptor(mutation, volumeRoot: true));
        }
        Assert.Throws<InvalidDataException>(() => WindowsProtectedBrokerLease.RequireProtectedDescriptor(
            new RawSecurityDescriptor("O:BUG:SYD:P(A;;FA;;;BA)(A;;FRFX;;;BU)"), volumeRoot: false));
        Assert.Throws<InvalidDataException>(() => WindowsProtectedBrokerLease.RequireProtectedDescriptor(
            new RawSecurityDescriptor("O:BAG:SYD:NO_ACCESS_CONTROL"), volumeRoot: false));
    }

    /// <summary>A caller cannot redirect selection to a temporary path by constructing an installation ID.</summary>
    [Fact]
    public void RejectsRedirectedAndTemporaryBrokerPaths()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        Assert.Throws<InvalidDataException>(() => WindowsProtectedBrokerLease.OpenForInstalledBroker(@"..\replacement", new byte[32]));
        Assert.Throws<InvalidDataException>(() => WindowsProtectedBrokerLease.OpenProtectedFile(@"\\localhost\share\probe.exe", new byte[32]));
        using var directory = new Fixture();
        var digest = SHA256.HashData(File.ReadAllBytes(directory.Path));
        Assert.Throws<InvalidDataException>(() => WindowsProtectedBrokerLease.OpenProtectedFile(directory.Path, digest));
    }

    /// <summary>A machine-installed SDK image is opened through its physical volume spelling and retains its exact file identity.</summary>
    [Fact]
    public void OpensProtectedMachineImageAndRejectsAnUnpinnedDigest()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var path = Path.Combine(programFiles, "dotnet", "dotnet.exe");
        if (!File.Exists(path)) return;
        byte[] digest;
        using (var file = File.OpenRead(path)) digest = SHA256.HashData(file);

        using var first = WindowsProtectedBrokerLease.OpenProtectedFile(path, digest);
        using var second = WindowsProtectedBrokerLease.OpenProtectedFile(path, digest);
        Assert.StartsWith(@"\\?\Volume{", first.ResolvedPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(@"\dotnet\dotnet.exe", first.ResolvedPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(first.VolumeSerial, second.VolumeSerial);
        Assert.Equal(first.FileIndex, second.FileIndex);
        Assert.NotEqual(0ul, first.FileIndex);
        Assert.Equal(first.ImageFile, second.ImageFile);
        using (var ordinaryRead = File.OpenRead(path))
            Assert.Equal(WindowsMachineMsiUpdate.FileIdentity.Read(ordinaryRead.SafeFileHandle), first.ImageFile);
        Assert.NotEqual(default, first.ImageFile);
        Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None).Dispose());

        digest[0] ^= 0xff;
        Assert.Throws<InvalidDataException>(() => WindowsProtectedBrokerLease.OpenProtectedFile(path, digest));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("sharpite-broker-file-");

        internal Fixture() => File.WriteAllText(Path, "Inert fixture");

        internal string Path => System.IO.Path.Combine(root.FullName, WindowsMachineUpdatePolicy.BrokerExecutable);

        public void Dispose() => root.Delete(recursive: true);
    }
}
