extern alias SharpiteCli;

using SharpiteCli::Sharpite.Cli;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies configured UpgradeCodes and migration comparisons with Tauri.</summary>
public sealed class WixUpgradeCodeTests
{
    /// <summary>Matches independent UUIDv5 vectors for Tauri's exact case-sensitive product names.</summary>
    [Theory]
    [InlineData("Sharpite Demo", "a02f4668-43ba-5d7f-92c6-578bfdb2e494")]
    [InlineData("Tauri App", "2475f9e2-5e4f-5f8e-8e65-97840e4ebb7b")]
    [InlineData("Résumé 应用", "c0406b52-cdfc-529e-b146-501b82d75a82")]
    [InlineData("abc", "97908cc8-c6d5-5fa8-a9ba-f5e7107dd321")]
    [InlineData("ABC", "bd469943-b13f-5b4f-ad3d-0583718ce9ac")]
    public void TauriDefaultMatchesUuidVersionFive(string productName, string expected)
    {
        Assert.Equal(expected, InstallerInspection.TauriDefaultUpgradeCode(productName).ToString("D"));
    }

    /// <summary>Reads the same manifest as the bundler without deriving or replacing its family code.</summary>
    [Fact]
    public void ConfiguredCodeIsReadWithoutChangingTheManifest()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-wix-code-");
        try
        {
            var path = Path.Combine(fixture.FullName, "installer.json");
            const string input = """
                {"id":"org.sharpite.probe","name":"Sharpite Demo","publisher":"Sharpite",
                "version":"1.0.0","executable":"Probe.exe","upgradeCode":"428B043A-E9E6-44C7-B2AC-688B6CF456EA"}
                """;
            File.WriteAllText(path, input);
            var code = WindowsInstallerFiles.RequireMsiUpgradeCode(WindowsInstallerFiles.ReadManifest(path));
            Assert.Equal("428b043a-e9e6-44c7-b2ac-688b6cf456ea", code.ToString("D"));
            Assert.Equal(input, File.ReadAllText(path));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Requires an explicit, nonempty family code for a Sharpite manifest.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void RejectsMissingOrEmptyConfiguredCode(string? code)
    {
        var manifest = new WindowsInstallManifest("org.sharpite.probe", "Probe", "Sharpite", "1.0.0", "Probe.exe",
            code is null ? null : Guid.Parse(code));
        Assert.Throws<ArgumentException>(() => WindowsInstallerFiles.RequireMsiUpgradeCode(manifest));
    }
}
