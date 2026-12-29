using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies machine MSI staging boundaries without provisioning a protected directory or elevating.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMachineMsiStageTests
{
    /// <summary>The private stage and package grant access only to Administrators and SYSTEM.</summary>
    [Fact]
    public void RequiresPrivateDirectoryAndFileSecurityDescriptors()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string directory = "O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)";
        const string file = "O:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)";
        WindowsMachineMsiStage.RequirePrivateDescriptor(new RawSecurityDescriptor(directory), directory: true);
        WindowsMachineMsiStage.RequirePrivateDescriptor(new RawSecurityDescriptor(file), directory: false);

        Assert.Throws<InvalidDataException>(() => WindowsMachineMsiStage.RequirePrivateDescriptor(new RawSecurityDescriptor(directory), directory: false));
        Assert.Throws<InvalidDataException>(() => WindowsMachineMsiStage.RequirePrivateDescriptor(new RawSecurityDescriptor(file), directory: true));
        Assert.Throws<InvalidDataException>(() => WindowsMachineMsiStage.RequirePrivateDescriptor(
            new RawSecurityDescriptor(file.Replace("O:BA", "O:BU", StringComparison.Ordinal)), directory: false));
        Assert.Throws<InvalidDataException>(() => WindowsMachineMsiStage.RequirePrivateDescriptor(
            new RawSecurityDescriptor(file.Replace("D:P", "D:", StringComparison.Ordinal)), directory: false));
        Assert.Throws<InvalidDataException>(() => WindowsMachineMsiStage.RequirePrivateDescriptor(
            new RawSecurityDescriptor(file + "(A;;FR;;;BU)"), directory: false));
        Assert.Throws<InvalidDataException>(() => WindowsMachineMsiStage.RequirePrivateDescriptor(
            new RawSecurityDescriptor(file.Replace(";;;SY", ";;;BA", StringComparison.Ordinal)), directory: false));
    }

    /// <summary>We can independently lease the real Program Files root without writing to it.</summary>
    [Fact]
    public void AcquiresProgramFilesByItsPhysicalVolumePath()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        using var root = WindowsProtectedBrokerLease.OpenApprovedProgramFiles();
        Assert.StartsWith(@"\\?\Volume{", root.ResolvedPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(WindowsProtectedBrokerLease.IsCanonicalVolumePath(root.ResolvedPath));
        Assert.False(WindowsProtectedBrokerLease.IsCanonicalVolumePath(root.ResolvedPath + @"\..\elsewhere"));
        Assert.False(WindowsProtectedBrokerLease.IsCanonicalVolumePath(root.ResolvedPath + @"\package.msi:alternate"));
    }

    /// <summary>The native MSI reader can open the same copied file on its physical volume spelling.</summary>
    [Fact]
    public async Task VerifiesTheSameCopiedFileThroughItsPhysicalVolumePath()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var fixture = new WindowsMachineMsiUpdateTests.Fixture();
        fixture.Create();
        var registration = new WindowsMachinePolicyRegistration(1, "org.sharpite.msi-probe", "x64", "perMachine", "Probe.exe",
            "msi", "6d33f5c2-78bc-4876-a22c-9e2f1978df25", "1.0.0", key.ExportSubjectPublicKeyInfo());
        var policy = WindowsMachineUpdatePolicy.ParseRegistration(JsonSerializer.SerializeToUtf8Bytes(registration,
            WindowsMachinePolicyJson.Default.WindowsMachinePolicyRegistration), @"C:\Program Files\org.sharpite.msi-probe", Architecture.X64);
        var request = WindowsMachineMsiUpdate.VerifiedRequest.Authenticate(policy, fixture.Sign(policy, key));
        var copyDirectory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture.Path)!, "stage"));
        var copyPath = Path.Combine(copyDirectory.FullName, "staged.msi");
        var token = TestContext.Current.CancellationToken;
        WindowsMachineMsiUpdate.FileIdentity initial;
        string physicalPath;
        using (var source = File.OpenRead(fixture.Path))
        using (var copy = File.Open(copyPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            await WindowsMachineMsiStage.CopyExactAsync(source, copy, request.Size, token);
            initial = WindowsMachineMsiUpdate.FileIdentity.Read(copy.SafeFileHandle);
            physicalPath = WindowsProtectedBrokerLease.ReadFinalPath(copy.SafeFileHandle);
        }

        var verified = WindowsMachineMsiUpdate.OpenVerified(request, physicalPath);
        Assert.Equal(initial, verified.Identity);
        verified.Dispose();
        verified.Dispose();

        using (var copy = File.OpenWrite(copyPath)) copy.WriteByte(0);
        Assert.Throws<InvalidDataException>(() => WindowsMachineMsiUpdate.OpenVerified(request, physicalPath));
        File.Delete(physicalPath);
        Directory.Delete(Path.GetDirectoryName(physicalPath)!);
        Assert.False(Directory.Exists(copyDirectory.FullName));
    }

    /// <summary>The package can be copied in pieces, with EOF required at the signed byte count.</summary>
    [Fact]
    public async Task CopiesTheExactFramedByteCount()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bytes = Enumerable.Range(0, 100000).Select(value => (byte)value).ToArray();
        using var input = new FragmentedInput(bytes);
        using var output = new MemoryStream();
        await WindowsMachineMsiStage.CopyExactAsync(input, output, bytes.Length, TestContext.Current.CancellationToken);
        Assert.Equal(bytes, output.ToArray());
    }

    /// <summary>Truncated, oversized and zero-length streams cannot be accepted for validation.</summary>
    /// <param name="signedSize">The size authenticated by the update manifest.</param>
    /// <param name="inputBytes">The bytes supplied by the request.</param>
    [Theory]
    [InlineData(9L, 8)]
    [InlineData(8L, 9)]
    [InlineData(0L, 0)]
    public async Task RejectsWrongSizedInputWithoutWritingAnExtraByte(long signedSize, int inputBytes)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var input = new FragmentedInput(new byte[inputBytes]);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WindowsMachineMsiStage.CopyExactAsync(input, output,
            signedSize, TestContext.Current.CancellationToken));
        Assert.Equal(Math.Min(signedSize, inputBytes), output.Length);
    }

    /// <summary>Cancellation prevents the copy from feeding package validation.</summary>
    [Fact]
    public async Task CancellationStopsTheStageCopy()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var input = new FragmentedInput(new byte[8]);
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsMachineMsiStage.CopyExactAsync(input, output, 8,
            new CancellationToken(canceled: true)));
        Assert.Equal(0, output.Length);
    }

    private sealed class FragmentedInput(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], cancellationToken);
    }
}
