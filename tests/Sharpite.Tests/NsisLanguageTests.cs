extern alias SharpiteCli;

using System.Text.Json;
using SharpiteCli::Sharpite.Cli;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the NSIS installer locale configuration at script generation time.</summary>
public sealed class NsisLanguageTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("sharpite-test-nsis-languages-");

    /// <summary>Maps the supported compression names to fixed NSIS directives.</summary>
    [Theory]
    [InlineData("lzma", "SetCompressor lzma")]
    [InlineData("zlib", "SetCompressor zlib")]
    [InlineData("bzip2", "SetCompressor bzip2")]
    [InlineData("none", "SetCompress off")]
    public void EmitsConfiguredCompression(string compression, string directive)
    {
        string script = Generate($$"""{"compression":"{{compression}}"}""");

        Assert.Contains(directive, script, StringComparison.Ordinal);
    }

    /// <summary>Rejects compression names that NSIS does not support.</summary>
    [Fact]
    public void RejectsUnknownCompression()
    {
        var error = Assert.Throws<ArgumentException>(() => Generate("{\"compression\":\"zip\"}"));

        Assert.Contains("nsis.compression", error.Message, StringComparison.Ordinal);
    }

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
            """.ReplaceLineEndings("\n"), script, StringComparison.Ordinal);
        Assert.Contains("""
            !insertmacro MUI_UNPAGE_INSTFILES
            !insertmacro MUI_LANGUAGE "English"
            !insertmacro MUI_LANGUAGE "French"
            !insertmacro MUI_RESERVEFILE_LANGDLL
            """.ReplaceLineEndings("\n"), script, StringComparison.Ordinal);
        int readBuild = script.IndexOf("ReadRegStr $OldBuild ${ROOT} \"${OWNER}\" \"Build\"", StringComparison.Ordinal);
        int readFolder = script.IndexOf("ReadRegStr $1 ${ROOT} \"${OWNER}\" \"StartMenuFolder\"", StringComparison.Ordinal);
        int showChooser = script.IndexOf("!insertmacro MUI_LANGDLL_DISPLAY", StringComparison.Ordinal);
        Assert.True(readBuild >= 0 && readBuild < readFolder && readFolder < showChooser);
        Assert.Contains("""
                !define MUI_LANGDLL_ALWAYSSHOW
                !insertmacro MUI_LANGDLL_DISPLAY
                !undef MUI_LANGDLL_ALWAYSSHOW
            FunctionEnd
            """.ReplaceLineEndings("\n"), script, StringComparison.Ordinal);
        Assert.Contains("""
                ${If} $Pruning == 0
                    !insertmacro MUI_UNGETLANGUAGE
                ${EndIf}
            FunctionEnd
            """.ReplaceLineEndings("\n"), script, StringComparison.Ordinal);
        Assert.Contains("""
                ${If} $Pruning == 0
                    DeleteRegKey ${ROOT} "${ARP}"
                    DeleteRegValue ${ROOT} "${OWNER}" "Identity"
                    DeleteRegValue ${ROOT} "${OWNER}" "Build"
                    DeleteRegValue ${ROOT} "${OWNER}" "PendingBuild"
                    DeleteRegValue ${ROOT} "${OWNER}" "StartMenuFolder"
                    DeleteRegValue ${ROOT} "${OWNER}" "InstallLocation"
                    DeleteRegValue ${ROOT} "${OWNER}" "InstallMode"
                    DeleteRegValue ${ROOT} "${OWNER}" "LastSetupReceipt"
                    DeleteRegValue ${ROOT} "${OWNER}" "Installer Language"
            """.ReplaceLineEndings("\n"), script, StringComparison.Ordinal);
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

    /// <summary>A custom Start menu folder owns the shortcut and uninstall cleanup path.</summary>
    [Fact]
    public void UsesCustomStartMenuFolderForInstallAndUninstall()
    {
        string script = Generate("{\"startMenuFolder\":\"Acme\"}");

        Assert.Contains("$SMPROGRAMS\\Acme\\Language Test.lnk", script, StringComparison.Ordinal);
        Assert.Contains("CreateDirectory \"$SMPROGRAMS\\Acme\"", script, StringComparison.Ordinal);
        Assert.Contains("RMDir \"$SMPROGRAMS\\Acme\"", script, StringComparison.Ordinal);
        Assert.Contains("WriteRegStr ${ROOT} \"${OWNER}\" \"StartMenuFolder\" \"Acme\"", script, StringComparison.Ordinal);
        Assert.Contains("This installation uses a different Start menu folder", script, StringComparison.Ordinal);
        Assert.True(script.IndexOf("WriteRegStr ${ROOT} \"${OWNER}\" \"StartMenuFolder\" \"Acme\"", StringComparison.Ordinal) <
            script.IndexOf("CreateDirectory \"$SMPROGRAMS\\Acme\"", StringComparison.Ordinal));
    }

    /// <summary>Includes configured hook source and invokes each hook at its documented lifecycle boundary.</summary>
    [Fact]
    public void IncludesInstallerHooksAtLifecycleBoundaries()
    {
        string script = Generate("{\"installerHooks\":\"hooks.nsh\"}");

        Assert.Contains("!include \"installer-hooks.nsh\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("!include \"hooks.nsh\"", script, StringComparison.Ordinal);
        Assert.True(script.IndexOf("!ifmacrodef NSIS_HOOK_PREFINISHPAGE", StringComparison.Ordinal) <
            script.IndexOf("!insertmacro MUI_PAGE_FINISH", StringComparison.Ordinal));
        Assert.True(script.IndexOf("!insertmacro NSIS_HOOK_PREINSTALL", StringComparison.Ordinal) <
            script.IndexOf("WriteRegStr ${ROOT} \"${OWNER}\" \"Identity\"", StringComparison.Ordinal));
        Assert.True(script.IndexOf("!insertmacro NSIS_HOOK_POSTINSTALL", StringComparison.Ordinal) >
            script.IndexOf("DeleteRegValue ${ROOT} \"${OWNER}\" \"PendingBuild\"", StringComparison.Ordinal));
        int uninstallSection = script.IndexOf("Section \"Uninstall\"", StringComparison.Ordinal);
        int preUninstall = script.IndexOf("!insertmacro NSIS_HOOK_PREUNINSTALL", uninstallSection, StringComparison.Ordinal);
        int uninstallFileRead = script.IndexOf("ReadRegStr $0 ${ROOT} \"${OWNER}\\Files\"", uninstallSection, StringComparison.Ordinal);
        Assert.True(uninstallSection >= 0 && preUninstall < uninstallFileRead);
        Assert.True(script.IndexOf("!insertmacro NSIS_HOOK_POSTUNINSTALL", StringComparison.Ordinal) >
            script.IndexOf("DeleteRegKey /ifempty ${ROOT} \"${OWNER}\"", StringComparison.Ordinal));
    }

    /// <summary>Leaves generated scripts unchanged when no hook asset is configured.</summary>
    [Fact]
    public void OmitsInstallerHooksByDefault()
    {
        string script = Generate("{}");

        Assert.DoesNotContain("installer-hooks.nsh", script, StringComparison.Ordinal);
        Assert.DoesNotContain("NSIS_HOOK_", script, StringComparison.Ordinal);
    }

    /// <summary>Uses the checked custom scope page and SHCTX for the NSIS mixed install mode.</summary>
    [Fact]
    public void ConfiguresMixedInstallModeWithoutChangingFixedDefaults()
    {
        string script = Generate("{\"installMode\":\"both\"}");

        Assert.Contains("Var InstallMode", script, StringComparison.Ordinal);
        Assert.Contains("Page custom SharpiteInstallModePage SharpiteInstallModeLeave", script, StringComparison.Ordinal);
        Assert.Contains("Function SharpiteInitializeInstallMode", script, StringComparison.Ordinal);
        Assert.Contains("${GetOptions} $1 \"/CurrentUser\"", script, StringComparison.Ordinal);
        Assert.Contains("${GetOptions} $1 \"/AllUsers\"", script, StringComparison.Ordinal);
        Assert.Contains("Function SharpiteElevateAndWait", script, StringComparison.Ordinal);
        Assert.Contains("RequestExecutionLevel user", script, StringComparison.Ordinal);
        Assert.DoesNotContain("MULTIUSER_", script, StringComparison.Ordinal);
        Assert.Contains("!define ROOT SHCTX", script, StringComparison.Ordinal);
        Assert.Contains("WriteRegStr ${ROOT}", script, StringComparison.Ordinal);
        Assert.Contains("\"InstallMode\"", script, StringComparison.Ordinal);
        Assert.Contains("$InstallMode", script, StringComparison.Ordinal);
        Assert.Contains("\"InstallLocation\"", script, StringComparison.Ordinal);
        Assert.Contains("Multiple Sharpite installations use both Windows scopes", script, StringComparison.Ordinal);
        Assert.Contains("StrCpy $INSTDIR \"$InstallParent\\fixture\"", script, StringComparison.Ordinal);
        Assert.Contains("StrCpy $0 \"$INSTDIR\"", script, StringComparison.Ordinal);
        Assert.Contains("ExecShellWait \"runas\" \"$INSTDIR\\uninstall.exe\"", script, StringComparison.Ordinal);
        Assert.Contains("StrCmp $2 $7 0 sharpite_elevated_failed", script, StringComparison.Ordinal);
        Assert.Contains("WriteRegStr ${ROOT} \"${OWNER}\" \"LastSetupReceipt\" $SetupReceipt", script, StringComparison.Ordinal);
    }

    /// <summary>Keeps the language choice out of registry writes until the mixed scope has passed preflight.</summary>
    [Fact]
    public void MixedSetupSavesLanguageAfterScopeAndTokenChecks()
    {
        string script = Generate("""{"installMode":"both","languages":["English","French"],"displayLanguageSelector":true}""");

        Assert.DoesNotContain("!define MUI_LANGDLL_REGISTRY_ROOT", script, StringComparison.Ordinal);
        int tokenCheck = script.IndexOf("Call SharpiteIsElevated", StringComparison.Ordinal);
        int writeLanguage = script.IndexOf("WriteRegStr ${ROOT} \"${OWNER}\" \"Installer Language\" $LANGUAGE", StringComparison.Ordinal);
        Assert.True(tokenCheck >= 0 && tokenCheck < writeLanguage);
    }

    /// <summary>Rejects unsupported NSIS install modes.</summary>
    [Fact]
    public void RejectsUnknownInstallMode()
    {
        var error = Assert.Throws<ArgumentException>(() => Generate("{\"installMode\":\"portable\"}"));

        Assert.Contains("nsis.installMode", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Start menu folders cannot escape the Programs directory or use device names.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Acme\\Tools")]
    [InlineData("Acme/Tools")]
    [InlineData("..")]
    [InlineData("CON")]
    public void RejectsInvalidStartMenuFolder(string folder)
    {
        var error = Assert.Throws<ArgumentException>(() => Generate(JsonSerializer.Serialize(new { startMenuFolder = folder })));
        Assert.Contains("startMenuFolder", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Uses the chosen language dictionary and keeps absent entries in English.</summary>
    [Fact]
    public void CompilesCustomTextAsLangStringsWithLiteralDollarAndQuote()
    {
        File.WriteAllText(Path.Combine(scratch.FullName, "de.json"),
            JsonSerializer.Serialize(new { currentUserChoice = "Für \"mich\" (${NAME})" }));
        var script = Generate("""
            {"installMode":"both","languages":["English","German"],"customLanguageFiles":{"german":"de.json"}}
            """);
        Assert.Contains("LangString Sharpite_currentUserChoice ${LANG_GERMAN} \"Für $\\\"mich$\\\" (${SHARPITE_RUNTIME_DOLLAR}{NAME})\"", script);
        Assert.Contains("LangString Sharpite_currentUserChoice ${LANG_ENGLISH} \"Install for the current user\"", script);
        Assert.Contains("LangString Sharpite_allUsersChoice ${LANG_GERMAN} \"Install for all users (administrator required)\"", script);
        Assert.Contains("\"$(Sharpite_currentUserChoice)\"", script);
    }

    /// <summary>Rejects repeated language names and translations for a language outside the configured list.</summary>
    [Theory]
    [InlineData("""{"German":"de.json","german":"de.json"}""")]
    [InlineData("""{"French":"fr.json"}""")]
    public void RejectsDuplicateAndUnconfiguredLanguageFiles(string fileMap)
    {
        File.WriteAllText(Path.Combine(scratch.FullName, "de.json"), "{}");
        Assert.Throws<ArgumentException>(() => Generate($$"""
            {"languages":["English","German"],"customLanguageFiles":{{fileMap}}}
            """));
    }

    /// <summary>Rejects unknown keys, duplicate keys and strings that could span script lines.</summary>
    [Theory]
    [InlineData("""{"missingKey":"no"}""")]
    [InlineData("""{"scopePrompt":"a","scopePrompt":"b"}""")]
    [InlineData("""{"scopePrompt":"a\nb"}""")]
    public void RejectsInvalidTranslationKeysAndValues(string messages)
    {
        File.WriteAllText(Path.Combine(scratch.FullName, "de.json"), messages);
        Assert.Throws<InvalidDataException>(() => Generate("""
            {"languages":["English","German"],"customLanguageFiles":{"German":"de.json"}}
            """));
    }

    /// <summary>Keeps the default prerequisite diagnostics and lets translators place trusted substitutions.</summary>
    [Fact]
    public void CompilesPrerequisiteTranslationsWithBoundedPlaceholders()
    {
        const string version = "159.0.4402.72";
        string defaults = Generate("{}", minimumVersion: version, embedRuntime: true);
        Assert.Contains("This setup requires Windows 10 or later on x64.", defaults);
        Assert.Contains("DetailPrint \"Installing or updating the Microsoft Edge WebView2 Runtime.\"", defaults);
        Assert.Contains("DetailPrint \"WebView2 installer exit code: $R3\"", defaults);
        Assert.Contains($"Setup could not install Microsoft Edge WebView2 Runtime {version} or later.", defaults);

        File.WriteAllText(Path.Combine(scratch.FullName, "de.json"),
            JsonSerializer.Serialize(new
            {
                unsupportedWindows = "{architecture} wird ab Windows 10 unterstützt.",
                webView2Required = "{runtime} ist erforderlich.",
                webView2ExitCode = "{exitCode}: $R3 und \"Schließen\""
            }));
        const string options = """
            {"languages":["English","German"],"customLanguageFiles":{"German":"de.json"}}
            """;
        string embedded = Generate(options, minimumVersion: version, embedRuntime: true);
        Assert.Contains("LangString Sharpite_unsupportedWindows ${LANG_GERMAN} \"x64 wird ab Windows 10 unterstützt.\"", embedded);
        Assert.Contains("LangString Sharpite_webView2ExitCode ${LANG_GERMAN} \"$R3: ${SHARPITE_RUNTIME_DOLLAR}R3 und $\\\"Schließen$\\\"\"", embedded);
        Assert.Contains("DetailPrint \"$(Sharpite_webView2ExitCode)\"", embedded);

        string noRuntime = Generate(options, minimumVersion: version);
        Assert.Contains($"Microsoft Edge WebView2 Runtime {version} or later ist erforderlich.", noRuntime);
        Assert.Contains("\"$(Sharpite_webView2Required)\" /SD IDOK", noRuntime);
    }

    /// <summary>Requires precisely one placeholder in custom diagnostics that interpolate a value.</summary>
    [Theory]
    [InlineData("""{"unsupportedWindows":"Ohne Plattform"}""")]
    [InlineData("""{"webView2Required":"{runtime} {runtime}"}""")]
    [InlineData("""{"webView2ExitCode":"$R3"}""")]
    public void RejectsMissingOrRepeatedPrerequisitePlaceholder(string messages)
    {
        File.WriteAllText(Path.Combine(scratch.FullName, "de.json"), messages);
        Assert.Throws<InvalidDataException>(() => Generate("""
            {"languages":["English","German"],"customLanguageFiles":{"German":"de.json"}}
            """));
    }

    /// <summary>Renders online acquisition with a final runtime check and required scope checks.</summary>
    [Theory]
    [InlineData("currentUser", null)]
    [InlineData("perMachine", "159.0.4402.72")]
    [InlineData("both", null)]
    public void RendersOnlineBootstrapperPrerequisite(string mode, string? minimumVersion)
    {
        string script = Generate($$"""{"installMode":"{{mode}}"}""", minimumVersion: minimumVersion, downloadRuntime: true);
        Assert.Contains("Call EnsureWebView2Runtime", script);
        Assert.Contains("File \"/oname=sharpite-evergreen.dll\" \"sharpite-evergreen.dll\"", script);
        Assert.Contains("""LoadLibraryExW(w "$R0\sharpite-evergreen.dll", p 0, i 0x800)""", script);
        Assert.Contains("""GetProcAddress(p r0, m "SharpiteInstallWebView2Online")""", script);
        Assert.Contains("""'::$1(w "$R0") i.r3'""", script);
        Assert.Contains("Call HasWebView2Runtime\n    StrCmp $1 1 evergreen_done evergreen_failed", script);
        Assert.DoesNotContain("webview2-evergreen.exe", script);
        if (mode == "both")
            Assert.Contains("\"AllUsers\"\n        StrCmp $R2 1 0 evergreen_failed", script);
    }

    private string Generate(string options, string scope = "currentUser", string? minimumVersion = null,
        bool embedRuntime = false, bool downloadRuntime = false)
    {
        var manifest = JsonSerializer.Deserialize<WindowsInstallManifest>($$"""
            {
                "id": "fixture", "name": "Language Test", "publisher": "Fixture",
                "version": "1.0.0", "executable": "app.exe", "scope": "{{scope}}", "nsis": {{options}}
            }
            """, BundleFiles.ManifestJson)!;
        if (downloadRuntime)
            manifest = manifest with { WebView2 = new("downloadBootstrapper", MinimumVersion: minimumVersion) };
        using var files = new WindowsInstallerFiles(manifest, scratch.FullName,
            scratch.CreateSubdirectory("package"), scratch.FullName, "x64", ["app.exe"], null,
            embedRuntime ? "fixture-evergreen.exe" : null, minimumVersion);
        return NsisBundle.Generate(files, TestContext.Current.CancellationToken, scratch.FullName).ReplaceLineEndings("\n");
    }

    private static string[] LanguageMacros(string script) => script.Split('\n')
        .Where(line => line.StartsWith("!insertmacro MUI_LANGUAGE ", StringComparison.Ordinal)).ToArray();

    /// <inheritdoc/>
    public void Dispose() => scratch.Delete(recursive: true);
}
