extern alias SharpiteCli;

using System.Text.Json;
using SharpiteCli::Sharpite.Cli;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the NSIS installer locale configuration at script generation time.</summary>
public sealed class NsisLanguageTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("sharpite-test-nsis-languages-");

    /// <summary>The default setup loads English and does not include a chooser.</summary>
    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"languages\":null}")]
    public void DefaultsToEnglishWithoutAChooser(string options)
    {
        string script = Generate(options);

        Assert.Equal(["!insertmacro MUI_LANGUAGE \"English\""], LanguageMacros(script));
        Assert.DoesNotContain("MUI_LANGDLL", script, StringComparison.Ordinal);
        Assert.DoesNotContain("MUI_UNGETLANGUAGE", script, StringComparison.Ordinal);
    }

    /// <summary>Language names are emitted in configured order with canonical NSIS casing.</summary>
    [Fact]
    public void EmitsLanguagesInOrderWithoutAutomaticallyEnablingTheChooser()
    {
        string script = Generate("""{"languages":["german","PORTUGUESEBR","simpChinese"]}""");

        Assert.Equal([
            "!insertmacro MUI_LANGUAGE \"German\"",
            "!insertmacro MUI_LANGUAGE \"PortugueseBR\"",
            "!insertmacro MUI_LANGUAGE \"SimpChinese\""
        ], LanguageMacros(script));
        Assert.DoesNotContain("MUI_RESERVEFILE_LANGDLL", script, StringComparison.Ordinal);
        Assert.DoesNotContain("MUI_LANGDLL_DISPLAY", script, StringComparison.Ordinal);
    }

    /// <summary>The chooser uses the app's registry scope and is skipped during upgrade pruning.</summary>
    [Theory]
    [InlineData("currentUser", "HKCU")]
    [InlineData("perMachine", "HKLM")]
    public void ConfiguresTheChooserForTheInstallerAndUninstaller(string scope, string registryRoot)
    {
        string script = Generate("""{"languages":["English","French"],"displayLanguageSelector":true}""", scope);

        Assert.Contains($"!define ROOT {registryRoot}\n", script, StringComparison.Ordinal);
        Assert.Contains("""
            !define MUI_LANGDLL_REGISTRY_ROOT ${ROOT}
            !define MUI_LANGDLL_REGISTRY_KEY "${OWNER}"
            !define MUI_LANGDLL_REGISTRY_VALUENAME "Installer Language"
            !insertmacro MUI_PAGE_WELCOME
            """, script, StringComparison.Ordinal);
        Assert.Contains("""
            !insertmacro MUI_UNPAGE_INSTFILES
            !insertmacro MUI_LANGUAGE "English"
            !insertmacro MUI_LANGUAGE "French"
            !insertmacro MUI_RESERVEFILE_LANGDLL
            """, script, StringComparison.Ordinal);
        Assert.Contains("""
                ReadRegStr $OldBuild ${ROOT} "${OWNER}" "Build"
                !define MUI_LANGDLL_ALWAYSSHOW
                !insertmacro MUI_LANGDLL_DISPLAY
                !undef MUI_LANGDLL_ALWAYSSHOW
            FunctionEnd
            """, script, StringComparison.Ordinal);
        Assert.Contains("""
                ${If} $Pruning == 0
                    !insertmacro MUI_UNGETLANGUAGE
                ${EndIf}
            FunctionEnd
            """, script, StringComparison.Ordinal);
        Assert.Contains("""
                ${If} $Pruning == 0
                    DeleteRegKey ${ROOT} "${ARP}"
                    DeleteRegValue ${ROOT} "${OWNER}" "Identity"
                    DeleteRegValue ${ROOT} "${OWNER}" "Build"
                    DeleteRegValue ${ROOT} "${OWNER}" "PendingBuild"
                    DeleteRegValue ${ROOT} "${OWNER}" "Installer Language"
            """, script, StringComparison.Ordinal);
    }

    /// <summary>Rejects unsafe script inputs and nonsensical language selection settings.</summary>
    [Theory]
    [InlineData("{\"languages\":[]}")]
    [InlineData("{\"languages\":[\"en-US\"]}")]
    [InlineData("{\"languages\":[\"English\",\"ENGLISH\"]}")]
    [InlineData("{\"languages\":[\"French\",null]}")]
    [InlineData("{\"languages\":[\"${NSISDIR}\"]}")]
    [InlineData("{\"languages\":[\"English\\\"\\n!include\"]}")]
    [InlineData("{\"displayLanguageSelector\":true}")]
    [InlineData("{\"languages\":[\"Danish\"],\"displayLanguageSelector\":true}")]
    public void RejectsInvalidLanguageConfiguration(string options) =>
        Assert.Throws<ArgumentException>(() => Generate(options));

    /// <summary>Installer messages are bounded by the stock NSIS language set.</summary>
    [Fact]
    public void RejectsOversizedLanguageList()
    {
        string languages = JsonSerializer.Serialize(Enumerable.Repeat("English", 68));
        string options = $$"""{"languages":{{languages}}}""";
        var error = Assert.Throws<ArgumentException>(() => Generate(options));
        Assert.Contains("between 1 and 67", error.Message, StringComparison.Ordinal);
    }

    private string Generate(string options, string scope = "currentUser")
    {
        var manifest = JsonSerializer.Deserialize<WindowsInstallManifest>($$"""
            {
                "id": "fixture", "name": "Language Test", "publisher": "Fixture",
                "version": "1.0.0", "executable": "app.exe", "scope": "{{scope}}", "nsis": {{options}}
            }
            """, BundleFiles.ManifestJson)!;
        using var files = new WindowsInstallerFiles(manifest, scratch.FullName,
            scratch.CreateSubdirectory("package"), scratch.FullName, "x64", ["app.exe"], null, null, null);
        return NsisBundle.Generate(files, TestContext.Current.CancellationToken).ReplaceLineEndings("\n");
    }

    private static string[] LanguageMacros(string script) => script.Split('\n')
        .Where(line => line.StartsWith("!insertmacro MUI_LANGUAGE ", StringComparison.Ordinal)).ToArray();

    /// <inheritdoc/>
    public void Dispose() => scratch.Delete(recursive: true);
}
