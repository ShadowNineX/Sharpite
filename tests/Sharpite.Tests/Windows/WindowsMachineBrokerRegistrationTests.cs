using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies broker pins and installed application identity through offline policy parsing.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMachineBrokerRegistrationTests
{
    private const string AppId = "org.sharpite.machine-registration";
    private const string ProgramFiles = @"C:\Program Files";
    private const string InstallDirectory = ProgramFiles + "\\" + AppId;
    private const string ApplicationPath = InstallDirectory + "\\Probe.exe";
    private const string Target = "win-x64-machine-msi";

    /// <summary>Registrations written before broker provisioning still authenticate releases.</summary>
    [Fact]
    public void RegistrationWithoutBrokerPinStillAuthenticatesTheMachineFeed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var saved = Serialize(Registration(key));
        using var json = JsonDocument.Parse(saved);
        Assert.False(json.RootElement.TryGetProperty("brokerSha256", out _));

        var policy = WindowsMachineUpdatePolicy.ParseRegistration(saved, InstallDirectory, Architecture.X64);
        var manifest = new UpdateManifest(1, AppId, Target, "1.1.0", "https://updates.example/package.msi", 10, new string('a', 64));
        Assert.Equal(manifest, policy.VerifyRelease(manifest.Sign(key)));
        Assert.Throws<InvalidDataException>(() => policy.RequireBrokerPin(ApplicationPath).ToArray());
    }

    /// <summary>Only an installed app matching the registration receives the exact stored SHA-256 pin.</summary>
    [Fact]
    public void BrokerPinBindsToTheRegisteredApplicationAndArchitecture()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var digest = SHA256.HashData("inert broker fixture"u8);
        var saved = Serialize(Registration(key) with { BrokerSha256 = digest });
        using var json = JsonDocument.Parse(saved);
        Assert.Equal(digest, json.RootElement.GetProperty("brokerSha256").GetBytesFromBase64());

        var policy = WindowsMachineUpdatePolicy.ParseRegistration(saved, InstallDirectory, Architecture.X64);
        Assert.Equal(digest, policy.RequireBrokerPin(ApplicationPath).ToArray());
        Assert.Equal(digest, policy.RequireBrokerPin(InstallDirectory + "\\PROBE.EXE").ToArray());
        Assert.Throws<InvalidDataException>(() => policy.RequireBrokerPin(InstallDirectory + "\\Other.exe").ToArray());
        Assert.Throws<InvalidDataException>(() => policy.RequireBrokerPin(@"C:\Program Files\other.app\Probe.exe").ToArray());
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.ParseRegistration(saved, InstallDirectory, Architecture.Arm64));
    }

    /// <summary>The preparation boundary rejects pins of any other digest size.</summary>
    /// <param name="length">The invalid pin length.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(33)]
    public void BrokerPreparationRequiresFixedSha256Size(int length)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var saved = Serialize(Registration(key) with { BrokerSha256 = new byte[length] });
        var policy = WindowsMachineUpdatePolicy.ParseRegistration(saved, InstallDirectory, Architecture.X64);
        Assert.Throws<InvalidDataException>(() => policy.RequireBrokerPin(ApplicationPath).ToArray());
    }

    /// <summary>Machine registration discovery uses an immediate Program Files application directory.</summary>
    [Fact]
    public void ApplicationOriginRejectsTemporaryPathsAndTheBrokerExecutable()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(InstallDirectory, WindowsMachineUpdatePolicy.GetApplicationDirectory(ApplicationPath, ProgramFiles));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.GetApplicationDirectory(
            @"C:\Users\Probe\AppData\Local\Temp\Probe.exe", ProgramFiles));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.GetApplicationDirectory(
            InstallDirectory + @"\child\Probe.exe", ProgramFiles));
        Assert.Throws<InvalidDataException>(() => WindowsMachineUpdatePolicy.GetApplicationDirectory(
            InstallDirectory + "\\" + WindowsMachineUpdatePolicy.BrokerExecutable, ProgramFiles));
    }

    private static WindowsMachinePolicyRegistration Registration(ECDsa key) =>
        new(1, AppId, "x64", "perMachine", "Probe.exe", "msi", "6d33f5c2-78bc-4876-a22c-9e2f1978df25", "1.0.0",
            key.ExportSubjectPublicKeyInfo());

    private static byte[] Serialize(WindowsMachinePolicyRegistration registration) =>
        JsonSerializer.SerializeToUtf8Bytes(registration, WindowsMachinePolicyJson.Default.WindowsMachinePolicyRegistration);
}
