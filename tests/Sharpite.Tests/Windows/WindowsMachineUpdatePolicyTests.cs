using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies machine update identity and trust without provisioning an installer or elevating.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMachineUpdatePolicyTests
{
    private const string AppId = "org.sharpite.machine-probe";
    private const string ProgramFiles = "C:\\Program Files";
    private const string InstallDirectory = ProgramFiles + "\\" + AppId;
    private const string Broker = InstallDirectory + "\\sharpite-update-broker.exe";

    /// <summary>The broker identity comes from the fixed installed executable path.</summary>
    [Fact]
    public void ReadRequiresTheFixedProgramFilesLayout()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(InstallDirectory, WindowsMachineUpdatePolicy.GetInstallDirectory(Broker, ProgramFiles));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.GetInstallDirectory(
            "C:\\Users\\Test\\AppData\\Local\\Temp\\sharpite-update-broker.exe", ProgramFiles));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.GetInstallDirectory(
            InstallDirectory + "\\other.exe", ProgramFiles));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.GetInstallDirectory(
            InstallDirectory + "\\..\\" + AppId + "\\sharpite-update-broker.exe", ProgramFiles));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.LoadForCurrentBroker());
    }

    /// <summary>The installed registration binds architecture, kind, app and publisher before a release can be offered.</summary>
    /// <param name="architecture">The installed broker architecture.</param>
    /// <param name="name">The architecture in the machine update feed.</param>
    /// <param name="kind">The package kind in that feed.</param>
    [Theory]
    [InlineData(Architecture.X86, "x86", "msi")]
    [InlineData(Architecture.X64, "x64", "exe")]
    [InlineData(Architecture.Arm64, "arm64", "msi")]
    public void VerifiesOnlyThePinnedMachineFeed(Architecture architecture, string name, string kind)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var target = $"win-{name}-machine-{kind}";
        var policy = Parse(Registration(key) with { Architecture = name, PackageKind = kind }, architecture);
        var release = new UpdateManifest(1, AppId, target, "1.1.0", "https://updates.example/package", 7, new string('a', 64));

        Assert.Equal(InstallDirectory + "\\Machine Probe.exe", policy.AppExecutable);
        Assert.Equal("machine-probe-family", policy.PackageFamily);
        Assert.Equal(target, policy.Target);
        Assert.Equal(release, policy.VerifyRelease(release.Sign(key)));
        Assert.Throws<InvalidDataException>(() => policy.VerifyRelease(release.Sign(other)));
        Assert.Throws<InvalidDataException>(() => policy.VerifyRelease((release with { AppId = "other.app" }).Sign(key)));
        Assert.Throws<InvalidDataException>(() => policy.VerifyRelease((release with { Version = "1.0.0" }).Sign(key)));
        Assert.Throws<InvalidDataException>(() => policy.VerifyRelease((release with { Target = $"win-{name}-{kind}" }).Sign(key)));
        Assert.Throws<InvalidDataException>(() => policy.VerifyRelease((release with { Target = $"win-{name}-machine-portable" }).Sign(key)));
    }

    /// <summary>A machine registration cannot point to another scope, installation or publishing curve.</summary>
    [Fact]
    public void RegistrationRejectsDifferentInstallationsAndUnsupportedKeys()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var unsupported = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var registration = Registration(key);
        Assert.Throws<InvalidDataException>(() => Parse(registration with { Scope = "currentUser" }));
        Assert.Throws<InvalidDataException>(() => Parse(registration with { PackageKind = "portable" }));
        Assert.Throws<InvalidDataException>(() => Parse(registration with { AppId = "other.app" }));
        Assert.Throws<InvalidDataException>(() => Parse(registration with { Architecture = "x86" }));
        Assert.Throws<InvalidDataException>(() => Parse(registration with { AppExecutable = "..\\Other.exe" }));
        Assert.Throws<InvalidDataException>(() => Parse(registration with { AppExecutable = "COM¹.exe" }));
        Assert.Throws<InvalidDataException>(() => Parse(registration with { AppExecutable = "sharpite-update-broker.exe" }));
        Assert.Throws<InvalidDataException>(() => Parse(registration with { PublisherKey = [.. registration.PublisherKey, 0] }));
        Assert.Throws<CryptographicException>(() => Parse(registration with { PublisherKey = unsupported.ExportSubjectPublicKeyInfo() }));
    }

    /// <summary>Users can read machine policy but cannot own its registry key or alter it.</summary>
    [Fact]
    public void RejectsUserWriteAndUntrustedOwnershipInMachineRegistryDescriptors()
    {
        if (!OperatingSystem.IsWindows()) return;
        WindowsMachineUpdatePolicy.RequireProtectedDescriptor(new RawSecurityDescriptor(
            "O:BAG:SYD:P(A;;KA;;;SY)(A;;KA;;;BA)(A;;KR;;;BU)"));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.RequireProtectedDescriptor(new RawSecurityDescriptor(
            "O:BAG:SYD:P(A;;KA;;;SY)(A;;KA;;;BA)(A;;KW;;;BU)")));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.RequireProtectedDescriptor(new RawSecurityDescriptor(
            "O:BAG:SYD:P(A;;KA;;;SY)(A;;KA;;;BA)(A;;WD;;;BU)")));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.RequireProtectedDescriptor(new RawSecurityDescriptor(
            "O:BUG:SYD:P(A;;KA;;;SY)(A;;KA;;;BA)(A;;KR;;;BU)")));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.RequireProtectedDescriptor(new RawSecurityDescriptor(
            "O:BAG:SYD:NO_ACCESS_CONTROL")));
    }

    private static WindowsMachinePolicyRegistration Registration(ECDsa key) =>
        new(1, AppId, "x64", "perMachine", "Machine Probe.exe", "msi", "machine-probe-family", "1.0.0",
            key.ExportSubjectPublicKeyInfo());

    private static WindowsMachineUpdatePolicy Parse(WindowsMachinePolicyRegistration registration, Architecture architecture = Architecture.X64) =>
        WindowsMachineUpdatePolicy.ParseRegistration(
            JsonSerializer.SerializeToUtf8Bytes(registration, WindowsMachinePolicyJson.Default.WindowsMachinePolicyRegistration),
            InstallDirectory, architecture);
}
