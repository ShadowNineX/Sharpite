extern alias SharpiteCli;

using System.Text;
using System.Text.Json;
using SharpiteCli::Sharpite.Cli;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Verifies NSIS license staging and page generation without running setup.</summary>
public sealed class NsisLicenseTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("sharpite-test-nsis-license-");

    /// <summary>Installer and uninstaller icons override their own executable independently.</summary>
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void GeneratesIndependentIconOverrides(bool installer, bool uninstaller, bool applicationIcon)
    {
        var options = JsonSerializer.Serialize(new
        {
            installerIcon = installer ? "setup.ico" : null,
            uninstallerIcon = uninstaller ? "remove.ico" : null
        });
        var application = JsonSerializer.Deserialize<WindowsInstallManifest>($$"""
            {
                "id": "fixture", "name": "Icon Test", "publisher": "Fixture",
                "version": "1.0.0", "executable": "app.exe", "nsis": {{options}}
            }
            """, BundleFiles.ManifestJson)!;
        var staging = scratch.CreateSubdirectory("package");
        string? icon = applicationIcon ? Path.Combine(scratch.FullName, "product.ico") : null;
        using var files = new WindowsInstallerFiles(application, scratch.FullName, staging, scratch.FullName,
            "x64", ["app.exe"], icon, null, null);

        var script = NsisBundle.Generate(files, TestContext.Current.CancellationToken);

        var expectedInstaller = installer ? "installer.ico" : applicationIcon ? "product.ico" : null;
        var expectedUninstaller = uninstaller ? "uninstaller.ico" : applicationIcon ? "product.ico" : null;
        var lines = script.ReplaceLineEndings("\n").Split('\n');
        Assert.Equal(expectedInstaller is null ? [] : [$"Icon \"{expectedInstaller}\""],
            lines.Where(line => line.StartsWith("Icon ", StringComparison.Ordinal)));
        Assert.Equal(expectedUninstaller is null ? [] : [$"UninstallIcon \"{expectedUninstaller}\""],
            lines.Where(line => line.StartsWith("UninstallIcon ", StringComparison.Ordinal)));
    }

    /// <summary>A license is opt-in and its page references only the fixed staged filename.</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("\"nsis\": {},", false)]
    [InlineData("\"nsis\": { \"licenseFile\": \"terms ${NAME}.txt\" },", true)]
    public void GeneratesOptionalLicensePage(string settings, bool hasLicense)
    {
        var application = JsonSerializer.Deserialize<WindowsInstallManifest>($$"""
            {
                {{settings}}
                "id": "fixture", "name": "License Test", "publisher": "Fixture",
                "version": "1.0.0", "executable": "app.exe"
            }
            """, BundleFiles.ManifestJson)!;
        using var files = new WindowsInstallerFiles(application, scratch.FullName,
            scratch.CreateSubdirectory("package"), scratch.FullName, "x64", ["app.exe"], null, null, null);
        var script = NsisBundle.Generate(files, TestContext.Current.CancellationToken).ReplaceLineEndings("\n");

        const string welcome = "!insertmacro MUI_PAGE_WELCOME\n";
        const string license = "!insertmacro MUI_PAGE_LICENSE \"installer-license.txt\"\n";
        const string install = "!insertmacro MUI_PAGE_INSTFILES\n";
        Assert.Contains(welcome + (hasLicense ? license : "") + install, script, StringComparison.Ordinal);
        Assert.DoesNotContain("terms ${NAME}.txt", script, StringComparison.Ordinal);
    }

    /// <summary>Staging preserves Unicode and emits the license text as BOM-marked Windows text.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StagesUtf8TermsInTheirOwnFile(bool sourceHasBom)
    {
        var input = scratch.CreateSubdirectory("licenses");
        var working = scratch.CreateSubdirectory("working");
        const string name = "terms ${NAME}.TXT";
        const string license = "café — use terms\n!include \"these are terms\"\r\nLast line";
        File.WriteAllText(Path.Combine(input.FullName, name), license, new UTF8Encoding(sourceHasBom));

        NsisBundle.StageLicense(Path.Combine(input.Name, name), scratch.FullName, working.FullName);

        var staged = Assert.Single(working.GetFiles());
        Assert.Equal("installer-license.txt", staged.Name);
        var bytes = File.ReadAllBytes(staged.FullName);
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal(license.ReplaceLineEndings("\r\n"), Encoding.UTF8.GetString(bytes.AsSpan(Encoding.UTF8.Preamble.Length)));
    }

    /// <summary>The compiler receives valid nonempty plain text within the bounded input size.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(" \n\t")]
    [InlineData("first\0second")]
    [InlineData(@"{\rtf1 false extension}")]
    public void RejectsInvalidLicenseContents(string contents)
    {
        File.WriteAllText(Path.Combine(scratch.FullName, "terms.txt"), contents);
        Assert.Throws<InvalidDataException>(() => NsisBundle.StageLicense("terms.txt", scratch.FullName, scratch.FullName));
        Assert.False(File.Exists(Path.Combine(scratch.FullName, "installer-license.txt")));
    }

    /// <summary>Malformed UTF-8 and oversized files fail before script generation.</summary>
    [Fact]
    public void RejectsInvalidEncodingAndOversizedInput()
    {
        var path = Path.Combine(scratch.FullName, "terms.txt");
        File.WriteAllBytes(path, [0xC3, 0x28]);
        Assert.Throws<InvalidDataException>(() => NsisBundle.StageLicense("terms.txt", scratch.FullName, scratch.FullName));

        using (var file = File.Create(path)) file.SetLength(1024 * 1024 + 1);
        Assert.Throws<InvalidDataException>(() => NsisBundle.StageLicense("terms.txt", scratch.FullName, scratch.FullName));

        File.WriteAllText(path, "a" + new string('\n', 512 * 1024));
        Assert.Throws<InvalidDataException>(() => NsisBundle.StageLicense("terms.txt", scratch.FullName, scratch.FullName));
    }

    /// <summary>Only a regular TXT file is accepted by the staging workflow.</summary>
    [Fact]
    public void RejectsInvalidLicensePaths()
    {
        scratch.CreateSubdirectory("folder.txt");
        File.WriteAllText(Path.Combine(scratch.FullName, "terms.rtf"), "not a text file");
        Assert.Throws<ArgumentException>(() => NsisBundle.StageLicense("", scratch.FullName, scratch.FullName));
        Assert.Throws<ArgumentException>(() => NsisBundle.StageLicense("terms.rtf", scratch.FullName, scratch.FullName));
        Assert.Throws<ArgumentException>(() => NsisBundle.StageLicense("folder.txt", scratch.FullName, scratch.FullName));
        Assert.Throws<FileNotFoundException>(() => NsisBundle.StageLicense("missing.txt", scratch.FullName, scratch.FullName));
    }

    /// <inheritdoc/>
    public void Dispose() => scratch.Delete(recursive: true);
}
