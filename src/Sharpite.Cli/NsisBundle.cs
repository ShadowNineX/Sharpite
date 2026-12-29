using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Sharpite.Cli;

/// <summary>Builds a Windows setup executable with the stock NSIS toolchain.</summary>
internal sealed partial class NsisBundle(ProcessRunner processes)
{
    private const string CompiledInstaller = "sharpite-package.exe";
    private const string Uninstaller = "uninstall.exe";
    private const string WebView2Installer = "webview2-evergreen.exe";
    private const string WebView2DownloadHelper = "sharpite-evergreen.dll";
    private const string HeaderImage = "installer-header.bmp";
    private const string UninstallerHeaderImage = "uninstaller-header.bmp";
    private const string SidebarImage = "installer-sidebar.bmp";
    private const string InstallerIcon = "installer.ico";
    private const string UninstallerIcon = "uninstaller.ico";
    private const string LicenseFile = "installer-license.txt";
    private const string InstallerHooks = "installer-hooks.nsh";
    private const int BitmapByteLimit = 16 * 1024 * 1024;
    private const int BitmapDimensionLimit = 4096;
    private const int LicenseByteLimit = 1024 * 1024;
    private static readonly UTF8Encoding LicenseEncoding = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    // Stock NSIS 3.13 ships both a base and a Modern UI language file for each identifier below.
    private static readonly string[] BuiltInLanguages =
    [
        "Afrikaans", "Albanian", "Arabic", "Armenian", "Asturian", "Basque", "Belarusian", "Bosnian", "Breton",
        "Bulgarian", "Catalan", "Corsican", "Croatian", "Czech", "Danish", "Dutch", "English", "Esperanto", "Estonian",
        "Farsi", "Finnish", "French", "Galician", "Georgian", "German", "Greek", "Hebrew", "Hindi", "Hungarian",
        "Icelandic", "Indonesian", "Irish", "Italian", "Japanese", "Korean", "Kurdish", "Latvian", "Lithuanian",
        "Luxembourgish", "Macedonian", "Malay", "Mongolian", "Norwegian", "NorwegianNynorsk", "Pashto", "Polish",
        "Portuguese", "PortugueseBR", "Romanian", "Russian", "ScotsGaelic", "Serbian", "SerbianLatin", "SimpChinese",
        "Slovak", "Slovenian", "Spanish", "SpanishInternational", "Swedish", "Tatar", "Thai", "TradChinese", "Turkish",
        "Ukrainian", "Uzbek", "Vietnamese", "Welsh"
    ];

    internal async Task<int> BuildAsync(string input, string manifestPath, string? output, CancellationToken token)
    {
        string compiler = processes.FindTool("makensis") ??
            throw new FileNotFoundException("Install NSIS 3 and add its makensis executable to PATH.");
        using var files = WindowsInstallerFiles.Stage(input, manifestPath, token);
        if (files.RelativeFiles.Any(path => path.Split(Path.DirectorySeparatorChar)[0]
            .Equals(Uninstaller, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"The NSIS installer reserves '{Uninstaller}' at the top level of the publish directory.");
        string destination = files.ResolveDestination(output, ".exe", "-setup");
        string working = Directory.CreateDirectory(Path.Combine(files.StagingDirectory, "nsis")).FullName;
        if (files.Manifest.Nsis is { } nsis)
        {
            string manifestDirectory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
            if (nsis.HeaderImage is { } header)
                StageBitmap(header, manifestDirectory, Path.Combine(working, HeaderImage), "nsis.headerImage");
            if (nsis.UninstallerHeaderImage is { } uninstallerHeader)
                StageBitmap(uninstallerHeader, manifestDirectory, Path.Combine(working, UninstallerHeaderImage), "nsis.uninstallerHeaderImage");
            if (nsis.SidebarImage is { } sidebar)
                StageBitmap(sidebar, manifestDirectory, Path.Combine(working, SidebarImage), "nsis.sidebarImage");
            if (nsis.LicenseFile is { } license)
                StageLicense(license, manifestDirectory, working);
            if (nsis.InstallerIcon is { } installerIcon)
            {
                var installerIconPath = ResolveRegularAsset(installerIcon, manifestDirectory, ".ico", "nsis.installerIcon", "ICO");
                File.Copy(installerIconPath, Path.Combine(working, InstallerIcon));
            }
            if (nsis.UninstallerIcon is { } uninstallerIcon)
            {
                var uninstallerIconPath = ResolveRegularAsset(uninstallerIcon, manifestDirectory, ".ico", "nsis.uninstallerIcon", "ICO");
                File.Copy(uninstallerIconPath, Path.Combine(working, UninstallerIcon));
            }
            if (nsis.InstallerHooks is { } installerHooks)
            {
                var installerHooksPath = ResolveRegularAsset(installerHooks, manifestDirectory, ".nsh", "nsis.installerHooks", "NSIS hook script");
                File.Copy(installerHooksPath, Path.Combine(working, InstallerHooks));
            }
        }
        var sources = Directory.CreateDirectory(Path.Combine(working, "payload"));
        for (int i = 0; i < files.RelativeFiles.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            // Only fixed numeric filenames enter the compiler's File directives as sources.
            File.Move(Path.Combine(files.PayloadDirectory, files.RelativeFiles[i]), Path.Combine(sources.FullName, SourceName(i)));
        }
        if (files.IconPath is { } icon) File.Copy(icon, Path.Combine(working, "product.ico"));
        if (files.WebView2InstallerPath is { } runtime)
            File.Copy(runtime, Path.Combine(working, WebView2Installer));
        if (files.DownloadsWebView2Bootstrapper)
            File.Move(files.StageWebView2NsisHelper(WebView2DownloadHelper), Path.Combine(working, WebView2DownloadHelper));
        File.WriteAllText(Path.Combine(working, "setup.nsi"),
            Generate(files, token, Path.GetDirectoryName(Path.GetFullPath(manifestPath))), new UTF8Encoding(true));

        string option = OperatingSystem.IsWindows() ? "/" : "-";
        var start = new ProcessStartInfo(compiler, [option + "NOCONFIG", option + "WX", option + "V3", "setup.nsi"])
        {
            WorkingDirectory = working
        };
        int status = await processes.RunAsync(start, token);
        if (status != 0) return status;
        token.ThrowIfCancellationRequested();
        await PublishAsync(Path.Combine(working, CompiledInstaller), destination, token);
        Console.WriteLine(destination);
        return 0;
    }

    internal static void StageLicense(string value, string directory, string working)
    {
        var path = ResolveRegularAsset(value, directory, ".txt", "nsis.licenseFile", "TXT");
        using var source = File.OpenRead(path);
        long length = source.Length;
        if (length > LicenseByteLimit)
            throw new InvalidDataException("nsis.licenseFile must be no larger than 1 MiB.");
        var bytes = new byte[(int)length];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1)
            throw new InvalidDataException("nsis.licenseFile changed while it was being read.");

        ReadOnlySpan<byte> content = bytes;
        if (content.StartsWith(LicenseEncoding.Preamble)) content = content[LicenseEncoding.Preamble.Length..];
        string license;
        try
        {
            license = LicenseEncoding.GetString(content);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("nsis.licenseFile must be UTF-8 text.", ex);
        }
        // The compiler detects RTF by its content after the BOM, regardless of filename.
        if (string.IsNullOrWhiteSpace(license) || license.Contains('\0') || license.StartsWith(@"{\rtf", StringComparison.Ordinal))
            throw new InvalidDataException("nsis.licenseFile must be nonempty plain text without null characters.");
        // NSIS expects CRLF and uses the build machine code page if text lacks a BOM.
        license = license.ReplaceLineEndings("\r\n");
        if (LicenseEncoding.GetByteCount(license) + LicenseEncoding.Preamble.Length > LicenseByteLimit)
            throw new InvalidDataException("nsis.licenseFile must be no larger than 1 MiB after Windows line-ending and BOM conversion.");
        File.WriteAllText(Path.Combine(working, LicenseFile), license, LicenseEncoding);
    }

    private static string ResolveRegularAsset(string value, string directory, string extension, string setting, string format)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"Set {setting} to a {format} file path.");
        var path = Path.GetFullPath(value, directory);
        if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Set {setting} to a regular {format} file.");
        path = Path.Combine(BundleFiles.ResolveDirectory(Path.GetDirectoryName(path)!), Path.GetFileName(path));
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new ArgumentException($"Set {setting} to a regular {format} file.");
        return path;
    }

    private static void StageBitmap(string value, string directory, string destination, string setting)
    {
        var path = ResolveRegularAsset(value, directory, ".bmp", setting, "BMP");
        using var source = File.OpenRead(path);
        ValidateBitmap(source, setting);
        source.Position = 0;
        using var staged = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(staged);
    }

    private static void ValidateBitmap(Stream source, string setting)
    {
        if (source.Length > BitmapByteLimit)
            throw new InvalidDataException($"{setting} must be a BMP file no larger than 16 MiB.");
        Span<byte> header = stackalloc byte[26];
        if (source.Length < header.Length)
            throw new InvalidDataException($"{setting} is not a complete BMP file.");
        source.ReadExactly(header);
        uint fileLength = BinaryPrimitives.ReadUInt32LittleEndian(header[2..]);
        uint pixelOffset = BinaryPrimitives.ReadUInt32LittleEndian(header[10..]);
        uint dibLength = BinaryPrimitives.ReadUInt32LittleEndian(header[14..]);
        bool coreHeader = dibLength == 12;
        if (header[0] != (byte)'B' || header[1] != (byte)'M' || fileLength > source.Length ||
            (!coreHeader && dibLength < 40) || pixelOffset < 14L + dibLength || pixelOffset >= fileLength)
            throw new InvalidDataException($"{setting} is not a complete BMP file.");

        int width, height, planes, depth;
        uint compression = 0, imageSize = 0;
        if (coreHeader)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(header[18..]);
            height = BinaryPrimitives.ReadUInt16LittleEndian(header[20..]);
            planes = BinaryPrimitives.ReadUInt16LittleEndian(header[22..]);
            depth = BinaryPrimitives.ReadUInt16LittleEndian(header[24..]);
        }
        else
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(header[18..]);
            height = BinaryPrimitives.ReadInt32LittleEndian(header[22..]);
            Span<byte> format = stackalloc byte[12];
            source.ReadExactly(format);
            planes = BinaryPrimitives.ReadUInt16LittleEndian(format);
            depth = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
            compression = BinaryPrimitives.ReadUInt32LittleEndian(format[4..]);
            imageSize = BinaryPrimitives.ReadUInt32LittleEndian(format[8..]);
        }
        long heightMagnitude = Math.Abs((long)height);
        if (width is < 1 or > BitmapDimensionLimit || heightMagnitude is < 1 or > BitmapDimensionLimit)
            throw new InvalidDataException($"{setting} must have BMP dimensions from 1 to {BitmapDimensionLimit} pixels.");
        if (planes != 1 || (depth is not (1 or 4 or 8 or 16 or 24 or 32) && !(depth == 0 && compression is 4 or 5)))
            throw new InvalidDataException($"{setting} does not have a supported BMP pixel layout.");

        // RGB and bitfield rows are padded to the next four-byte boundary.
        long bytesRequired = compression is 0 or 3 or 6
            ? ((width * depth + 31L) / 32 * 4) * heightMagnitude
            : imageSize;
        if (bytesRequired == 0 || Math.Max(bytesRequired, imageSize) > fileLength - pixelOffset)
            throw new InvalidDataException($"{setting} has an incomplete BMP pixel payload.");
    }

    private static async Task PublishAsync(string compiled, string destination, CancellationToken token)
    {
        string pending = Path.Combine(Path.GetDirectoryName(destination)!, $".sharpite-{Guid.NewGuid():N}.exe");
        bool created = false;
        try
        {
            using (var source = File.OpenRead(compiled))
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await source.CopyToAsync(output, token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pending, destination);
        }
        finally { if (created) File.Delete(pending); }
    }

    private static string SourceName(int index) => FormattableString.Invariant($"{index:D8}.bin");

    private static string Quote(string text) => $"\"{text}\"";

    // The preprocessor expands ${...} and $%...% before NSIS's runtime string parser.
    // A trusted definition introduces the dollar after the parser passes its original position.
    private static string RuntimeText(string value) => value.Replace("$", "${SHARPITE_RUNTIME_DOLLAR}", StringComparison.Ordinal)
        .Replace("\"", "$\\\"", StringComparison.Ordinal);

    private static string VersionText(string value) => value.Replace("$", "${SHARPITE_LITERAL_DOLLAR}", StringComparison.Ordinal)
        .Replace("\"", "$\\\"", StringComparison.Ordinal);

    private static string Destination(string folder, string relative) => Quote(folder + "\\" + RuntimeText(relative));

    private static string FileId(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

    private static string[] GetLanguages(WindowsNsisOptions? options)
    {
        string[] requested = options?.Languages ?? ["English"];
        if (requested.Length == 0 || requested.Length > BuiltInLanguages.Length)
            throw new ArgumentException($"Set nsis.languages to between 1 and {BuiltInLanguages.Length} built-in NSIS language identifiers.");
        if (options?.DisplayLanguageSelector == true && requested.Length < 2)
            throw new ArgumentException("Set at least two nsis.languages to enable nsis.displayLanguageSelector.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var languages = new string[requested.Length];
        for (int i = 0; i < requested.Length; i++)
        {
            string? identifier = requested[i];
            string? language = identifier is not null && identifier.All(char.IsAsciiLetter)
                ? Array.Find(BuiltInLanguages, name => name.Equals(identifier, StringComparison.OrdinalIgnoreCase))
                : null;
            if (language is null)
                throw new ArgumentException($"nsis.languages[{i}] must be a built-in NSIS language identifier such as English or German.");
            if (!seen.Add(language))
                throw new ArgumentException($"nsis.languages[{i}] duplicates {language}.");
            languages[i] = language;
        }
        return languages;
    }

    private static string GetCompression(WindowsNsisOptions? options) => options?.Compression?.ToLowerInvariant() switch
    {
        null or "lzma" => "SetCompressor lzma",
        "zlib" => "SetCompressor zlib",
        "bzip2" => "SetCompressor bzip2",
        "none" => "SetCompress off",
        _ => throw new ArgumentException("Set nsis.compression to none, zlib, bzip2 or lzma.")
    };

    internal static string Generate(WindowsInstallerFiles files, CancellationToken token, string? manifestDirectory = null)
    {
        var app = files.Manifest;
        var languages = GetLanguages(app.Nsis);
        var text = new InstallerMessages(app.Nsis?.CustomLanguageFiles, languages, manifestDirectory,
            files.Target, files.WebView2MinimumVersion);
        string compression = GetCompression(app.Nsis);
        bool languageSelector = app.Nsis?.DisplayLanguageSelector == true;
        string installMode = app.Nsis?.InstallMode ?? app.Scope;
        if (installMode is not ("currentUser" or "perMachine" or "both"))
            throw new ArgumentException("Choose nsis.installMode currentUser, perMachine or both.");
        bool mixed = installMode == "both";
        bool machine = installMode == "perMachine";
        bool x86 = files.Target == "x86";
        string install = mixed ? Quote($"placeholder\\{RuntimeText(app.Id)}") :
            Destination(machine ? (x86 ? "$PROGRAMFILES32" : "$PROGRAMFILES64") : "$LOCALAPPDATA\\Programs", app.Id);
        string startMenuFolder = RuntimeText(WindowsInstallerFiles.ValidateStartMenuFolder(app.Nsis?.StartMenuFolder) ?? app.Id);
        string startMenu = "$SMPROGRAMS\\" + startMenuFolder;
        string shortcut = Destination(startMenu, files.ShortcutName + ".lnk");
        string appPath = Destination("$INSTDIR", app.Executable);
        string identity = app.UpgradeCode?.ToString("D") ?? app.Id;
        string arch = files.Target == "arm64" ? "IsNativeARM64" : "IsNativeAMD64";
        string architectureCheck = x86 ? "" : $"    ${{OrIfNot}} ${{{arch}}}";
        int registryView = x86 ? 32 : 64;
        var paths = files.RelativeFiles.Select(path => path.Replace(Path.DirectorySeparatorChar, '\\')).ToArray();
        var folders = paths.SelectMany(ParentFolders).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        var nsi = new StringBuilder();
        nsi.AppendLine($$"""
            Unicode true
            !define SHARPITE_RUNTIME_DOLLAR "$$"
            !define SHARPITE_LITERAL_DOLLAR "$"
            Name "{{RuntimeText(app.Name)}}"
            OutFile "{{CompiledInstaller}}"
            InstallDir {{install}}
            RequestExecutionLevel {{(machine ? "admin" : "user")}}
            {{compression}}
            SetOverwrite try
            !include "MUI2.nsh"
            !include "x64.nsh"
            !include "WinVer.nsh"
            !include "FileFunc.nsh"
            {{(app.Nsis?.InstallerHooks is not null ? $"!include \"{InstallerHooks}\"" : "")}}
            !define ROOT {{(mixed ? "SHCTX" : machine ? "HKLM" : "HKCU")}}
            !define OWNER "Software\Sharpite\NSIS\{{app.Id}}"
            !define ARP "Software\Microsoft\Windows\CurrentVersion\Uninstall\Sharpite.NSIS.{{app.Id}}"
            !define BUILD "{{Guid.NewGuid():N}}"
            Var OldBuild
            Var Pruning
            Var FailureStage
            VIProductVersion "{{app.Version}}.0"
            VIAddVersionKey /LANG=1033 "ProductName" "{{VersionText(app.Name)}}"
            VIAddVersionKey /LANG=1033 "FileDescription" "{{VersionText(app.Name)}} Setup"
            VIAddVersionKey /LANG=1033 "CompanyName" "{{VersionText(app.Publisher)}}"
            VIAddVersionKey /LANG=1033 "FileVersion" "{{app.Version}}"
            VIAddVersionKey /LANG=1033 "ProductVersion" "{{app.Version}}"
            VIAddVersionKey /LANG=1033 "LegalCopyright" ""
            """);
        if (mixed)
            nsi.AppendLine($$"""
                Var InstallParent
                Var InstallMode
                Var InstallModeExplicit
                Var ElevationHandoff
                Var SetupReceipt
                Var InstallModePage
                Var InstallModePageAllUsers
                Var InstallModePageCurrentUser
                !include "nsDialogs.nsh"
                """);
        string? installerIcon = app.Nsis?.InstallerIcon is not null ? InstallerIcon : files.IconPath is not null ? "product.ico" : null;
        string? uninstallerIcon = app.Nsis?.UninstallerIcon is not null ? UninstallerIcon : files.IconPath is not null ? "product.ico" : null;
        if (installerIcon is not null) nsi.AppendLine($"Icon \"{installerIcon}\"");
        if (uninstallerIcon is not null) nsi.AppendLine($"UninstallIcon \"{uninstallerIcon}\"");
        if (app.Nsis is { HeaderImage: not null } or { UninstallerHeaderImage: not null })
            nsi.AppendLine("!define MUI_HEADERIMAGE");
        if (app.Nsis?.HeaderImage is not null)
            nsi.AppendLine($"!define MUI_HEADERIMAGE_BITMAP \"{HeaderImage}\"");
        if (app.Nsis?.UninstallerHeaderImage is not null)
            nsi.AppendLine($"!define MUI_HEADERIMAGE_UNBITMAP \"{UninstallerHeaderImage}\"");
        if (app.Nsis?.SidebarImage is not null)
            nsi.AppendLine($"!define MUI_WELCOMEFINISHPAGE_BITMAP \"{SidebarImage}\"");
        if (languageSelector && !mixed)
            nsi.AppendLine("""
                !define MUI_LANGDLL_REGISTRY_ROOT ${ROOT}
                !define MUI_LANGDLL_REGISTRY_KEY "${OWNER}"
                !define MUI_LANGDLL_REGISTRY_VALUENAME "Installer Language"
                """);
        nsi.AppendLine("!insertmacro MUI_PAGE_WELCOME");
        if (app.Nsis?.LicenseFile is not null)
            nsi.AppendLine($"!insertmacro MUI_PAGE_LICENSE \"{LicenseFile}\"");
        if (mixed)
        {
            nsi.AppendLine("Page custom SharpiteInstallModePage SharpiteInstallModeLeave");
        }
        nsi.AppendLine("!insertmacro MUI_PAGE_INSTFILES");
        if (app.Nsis?.InstallerHooks is not null)
        {
            nsi.AppendLine("!ifmacrodef NSIS_HOOK_PREFINISHPAGE");
            nsi.AppendLine("    !insertmacro NSIS_HOOK_PREFINISHPAGE");
            nsi.AppendLine("!endif");
        }
        nsi.AppendLine("!insertmacro MUI_PAGE_FINISH");
        nsi.AppendLine("!insertmacro MUI_UNPAGE_CONFIRM");
        nsi.AppendLine("!insertmacro MUI_UNPAGE_INSTFILES");
        foreach (string language in languages) nsi.AppendLine($"!insertmacro MUI_LANGUAGE \"{language}\"");
        text.AppendTranslations(nsi);
        if (languageSelector) nsi.AppendLine("!insertmacro MUI_RESERVEFILE_LANGDLL");
        if (mixed)
            AppendMixedModeSupport(nsi, identity, text);
        nsi.AppendLine();
        nsi.AppendLine($$"""
            Function .onInit
                ${IfNot} ${AtLeastWin10}
            {{architectureCheck}}
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("unsupportedWindows")}} /SD IDOK
                    SetErrorLevel 1
                    Abort
                ${EndIf}
            """);
        if (mixed)
            nsi.AppendLine($$"""
                SetRegView {{registryView}}
                StrCpy $INSTDIR "placeholder\{{RuntimeText(app.Id)}}"
                Call SharpiteInitializeInstallMode
            """);
        else
            nsi.AppendLine($"                SetShellVarContext {(machine ? "all" : "current")}\n                SetRegView {registryView}\n                StrCpy $INSTDIR {install}");
        if (!mixed)
            nsi.AppendLine($$"""
                ReadRegStr $0 ${ROOT} "${OWNER}" "Identity"
                ${If} $0 != ""
                ${AndIf} $0 != "{{identity}}"
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("upgradeIdentity")}} /SD IDOK
                    SetErrorLevel 1
                    Abort
                ${EndIf}
                ReadRegStr $OldBuild ${ROOT} "${OWNER}" "Build"
                ReadRegStr $2 ${ROOT} "${OWNER}" "PendingBuild"
                ${If} $OldBuild != ""
                ${OrIf} $2 != ""
                    ReadRegStr $1 ${ROOT} "${OWNER}" "StartMenuFolder"
                    ${If} $1 == ""
                        StrCpy $1 "{{RuntimeText(app.Id)}}"
                    ${EndIf}
                    ${If} $1 != "{{startMenuFolder}}"
                        MessageBox MB_OK|MB_ICONSTOP {{text.Get("startMenuFolderMismatch")}} /SD IDOK
                        SetErrorLevel 12
                        Abort
                    ${EndIf}
                ${EndIf}
            """);
        if (languageSelector)
            nsi.AppendLine("""
                    !define MUI_LANGDLL_ALWAYSSHOW
                    !insertmacro MUI_LANGDLL_DISPLAY
                    !undef MUI_LANGDLL_ALWAYSSHOW
                """);
        nsi.AppendLine($$"""
            FunctionEnd

            Function un.onInit
                SetRegView {{registryView}}
            """);
        if (mixed)
            nsi.AppendLine($$"""
                StrCpy $0 "$INSTDIR"
                ${un.GetParameters} $3
                StrCpy $ElevationHandoff 0
                ClearErrors
                ${un.GetOptions} $3 "/SHARPITE_ELEVATED" $8
                ${IfNot} ${Errors}
                    ${If} $8 != ""
                        SetErrorLevel 1
                        Abort
                    ${EndIf}
                    StrCpy $ElevationHandoff 1
                ${EndIf}
                ClearErrors
                ${un.GetOptions} $3 "/SHARPITE_ID=" $8
                ${IfNot} ${Errors}
                    ${If} $8 != "{{identity}}"
                        SetErrorLevel 1
                        Abort
                    ${EndIf}
                ${EndIf}
                ReadRegStr $1 HKCU "${OWNER}" "InstallLocation"
                ReadRegStr $2 HKCU "${OWNER}" "Identity"
                ReadRegStr $4 HKCU "${OWNER}" "Build"
                ReadRegStr $5 HKLM "${OWNER}" "InstallLocation"
                ReadRegStr $6 HKLM "${OWNER}" "Identity"
                ReadRegStr $7 HKLM "${OWNER}" "Build"
                StrCpy $8 "$LOCALAPPDATA\Programs\{{RuntimeText(app.Id)}}"
                StrCpy $9 "{{(x86 ? "$PROGRAMFILES32" : "$PROGRAMFILES64")}}\{{RuntimeText(app.Id)}}"
                ${If} $0 == $8
                ${AndIf} $1 == $8
                ${AndIf} $2 == "{{identity}}"
                ${AndIf} $4 != ""
                    StrCpy $InstallMode "CurrentUser"
                    SetShellVarContext current
                ${ElseIf} $0 == $9
                ${AndIf} $5 == $9
                ${AndIf} $6 == "{{identity}}"
                ${AndIf} $7 != ""
                    StrCpy $InstallMode "AllUsers"
                    SetShellVarContext all
                ${Else}
                    SetErrorLevel 31
                    Abort
                ${EndIf}
                StrCpy $INSTDIR $0
                ${If} $InstallMode == "AllUsers"
                    StrCpy $InstallParent "{{(x86 ? "$PROGRAMFILES32" : "$PROGRAMFILES64")}}"
                ${Else}
                    StrCpy $InstallParent "$LOCALAPPDATA\Programs"
                ${EndIf}
            """);
        if (mixed)
            nsi.AppendLine($$"""
                Call un.SharpiteIsElevated
                ${If} $InstallMode == "CurrentUser"
                ${AndIf} $0 == -1
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("uninstallToken")}} /SD IDOK
                    SetErrorLevel 16
                    Abort
                ${ElseIf} $InstallMode == "CurrentUser"
                ${AndIf} $0 == 1
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("uninstallElevatedCurrentUser")}} /SD IDOK
                    SetErrorLevel 15
                    Abort
                ${ElseIf} $InstallMode == "AllUsers"
                ${AndIf} $0 == -1
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("uninstallToken")}} /SD IDOK
                    SetErrorLevel 16
                    Abort
                ${ElseIf} $InstallMode == "AllUsers"
                ${AndIf} $0 == 0
                ${AndIf} $ElevationHandoff == 1
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("uninstallElevationFailed")}} /SD IDOK
                    SetErrorLevel 17
                    Abort
                ${ElseIf} $InstallMode == "AllUsers"
                ${AndIf} $0 == 0
                    StrCpy $R0 $InstallParent
                    Call un.CheckPath
                    StrCpy $R0 $INSTDIR
                    Call un.CheckPath
                    StrCpy $R0 "$INSTDIR\{{Uninstaller}}"
                    Call un.CheckPath
                    Call un.SharpiteElevateAndWait
                ${EndIf}
            """);
        else
            nsi.AppendLine($"                SetShellVarContext {(machine ? "all" : "current")}\n                StrCpy $INSTDIR {install}");
        nsi.AppendLine($$"""
                ReadRegStr $0 ${ROOT} "${OWNER}" "Identity"
                ReadRegStr $1 ${ROOT} "${OWNER}" "Build"
                ${If} $0 != "{{identity}}"
                ${OrIf} $1 != "${BUILD}"
                    SetErrorLevel 31
                    Abort
                ${EndIf}
                StrCpy $Pruning 0
                ${un.GetParameters} $0
                ClearErrors
                ${un.GetOptions} $0 "/SHARPITE_PRUNE" $1
                ${IfNot} ${Errors}
                    ReadRegStr $1 ${ROOT} "${OWNER}" "PendingBuild"
                    ${If} $1 == ""
                    ${OrIf} $1 == "${BUILD}"
                        SetErrorLevel 32
                        Abort
                    ${EndIf}
                    StrCpy $Pruning 1
                ${EndIf}
            """);
        if (languageSelector && mixed)
            nsi.AppendLine("""
                    ${If} $Pruning == 0
                        ReadRegStr $0 ${ROOT} "${OWNER}" "Installer Language"
                        ${If} $0 != ""
                            StrCpy $LANGUAGE $0
                        ${EndIf}
                    ${EndIf}
                """);
        else if (languageSelector)
            nsi.AppendLine("""
                    ${If} $Pruning == 0
                        !insertmacro MUI_UNGETLANGUAGE
                    ${EndIf}
                """);
        nsi.AppendLine("FunctionEnd");
        AppendPathCheck(nsi, "", text);
        AppendPathCheck(nsi, "un.", text);
        if (files.ChecksWebView2Runtime)
            AppendWebView2Prerequisite(nsi, machine, mixed, x86, files.WebView2InstallerPath is not null,
                files.DownloadsWebView2Bootstrapper, files.WebView2MinimumVersion, text);
        AppendInstall(nsi, files, paths, folders, shortcut, startMenu, startMenuFolder, appPath, identity, mixed, machine, x86, token, text);
        AppendUninstall(nsi, files, paths, folders, shortcut, startMenu, mixed, machine, x86, token, text);
        return nsi.ToString();
    }

    private static IEnumerable<string> ParentFolders(string path)
    {
        for (int separator = path.IndexOf('\\'); separator >= 0; separator = path.IndexOf('\\', separator + 1))
            yield return path[..separator];
    }

    private static void AppendMixedModeSupport(StringBuilder nsi, string identity, InstallerMessages text)
    {
        nsi.AppendLine($$"""

            Function SharpiteInitializeInstallMode
                StrCpy $InstallMode "CurrentUser"
                StrCpy $InstallModeExplicit 0
                StrCpy $ElevationHandoff 0
                StrCpy $SetupReceipt ""
                ReadRegStr $0 HKLM "${OWNER}" "InstallMode"
                ${If} $0 == "AllUsers"
                    StrCpy $InstallMode "AllUsers"
                ${EndIf}
                ReadRegStr $0 HKCU "${OWNER}" "InstallMode"
                ${If} $0 == "CurrentUser"
                    StrCpy $InstallMode "CurrentUser"
                ${ElseIf} $0 == "AllUsers"
                    StrCpy $InstallMode "AllUsers"
                ${EndIf}
                ${GetParameters} $1
                StrCpy $2 0
                ClearErrors
                ${GetOptions} $1 "/SHARPITE_ELEVATED" $3
                ${IfNot} ${Errors}
                    ${If} $3 != ""
                        MessageBox MB_OK|MB_ICONSTOP {{text.Get("elevationMarkerValue")}} /SD IDOK
                        SetErrorLevel 1
                        Abort
                    ${EndIf}
                    StrCpy $ElevationHandoff 1
                ${EndIf}
                ClearErrors
                ${GetOptions} $1 "/SHARPITE_ID=" $3
                ${IfNot} ${Errors}
                    ${If} $3 != "{{RuntimeText(identity)}}"
                        MessageBox MB_OK|MB_ICONSTOP {{text.Get("elevationIdentity")}} /SD IDOK
                        SetErrorLevel 1
                        Abort
                    ${EndIf}
                ${EndIf}
                ClearErrors
                ${GetOptions} $1 "/SHARPITE_RECEIPT=" $3
                ${IfNot} ${Errors}
                    StrLen $4 $3
                    ${If} $ElevationHandoff != 1
                    ${OrIf} $4 != 38
                        SetErrorLevel 1
                        Abort
                    ${EndIf}
                    StrCpy $SetupReceipt $3
                ${EndIf}
                ClearErrors
                ${GetOptions} $1 "/CurrentUser" $3
                ${IfNot} ${Errors}
                    ${If} $3 != ""
                        MessageBox MB_OK|MB_ICONSTOP {{text.Get("currentUserOptionValue")}} /SD IDOK
                        SetErrorLevel 1
                        Abort
                    ${EndIf}
                    StrCpy $2 1
                    StrCpy $InstallModeExplicit 1
                    StrCpy $InstallMode "CurrentUser"
                ${EndIf}
                ClearErrors
                ${GetOptions} $1 "/AllUsers" $3
                ${IfNot} ${Errors}
                    ${If} $3 != ""
                        MessageBox MB_OK|MB_ICONSTOP {{text.Get("allUsersOptionValue")}} /SD IDOK
                        SetErrorLevel 1
                        Abort
                    ${EndIf}
                    ${If} $2 == 1
                        MessageBox MB_OK|MB_ICONSTOP {{text.Get("conflictingScopes")}} /SD IDOK
                        SetErrorLevel 1
                        Abort
                    ${EndIf}
                    StrCpy $InstallModeExplicit 1
                    StrCpy $InstallMode "AllUsers"
                ${EndIf}
            FunctionEnd

            Function SharpiteInstallModePage
                ${If} $InstallModeExplicit == 1
                    Abort
                ${EndIf}
                nsDialogs::Create 1018
                Pop $InstallModePage
                ${If} $InstallModePage == error
                    Abort
                ${EndIf}
                ${NSD_CreateLabel} 0 2u 100% 30u {{text.Get("scopePrompt")}}
                Pop $0
                ${NSD_CreateRadioButton} 15u 42u -15u 10u {{text.Get("allUsersChoice")}}
                Pop $InstallModePageAllUsers
                ${NSD_CreateRadioButton} 15u 62u -15u 10u {{text.Get("currentUserChoice")}}
                Pop $InstallModePageCurrentUser
                ${If} $InstallMode == "AllUsers"
                    SendMessage $InstallModePageAllUsers ${BM_SETCHECK} ${BST_CHECKED} 0
                ${Else}
                    SendMessage $InstallModePageCurrentUser ${BM_SETCHECK} ${BST_CHECKED} 0
                ${EndIf}
                nsDialogs::Show
            FunctionEnd

            Function SharpiteInstallModeLeave
                SendMessage $InstallModePageAllUsers ${BM_GETCHECK} 0 0 $0
                ${If} $0 == ${BST_CHECKED}
                    StrCpy $InstallMode "AllUsers"
                ${Else}
                    StrCpy $InstallMode "CurrentUser"
                ${EndIf}
            FunctionEnd
            """);

        foreach (string prefix in new[] { "", "un." })
            nsi.AppendLine($$"""

            Function {{prefix}}SharpiteIsElevated
                StrCpy $0 -1
                System::Call 'advapi32::OpenProcessToken(p -1, i 8, *p .r1) i.r2'
                StrCmp $2 1 0 sharpite_elevation_done
                System::Call 'advapi32::GetTokenInformation(p r1, i 20, *i .r3, i 4, *i .r4) i.r2'
                System::Call 'kernel32::CloseHandle(p r1)'
                StrCmp $2 1 0 sharpite_elevation_done
                StrCpy $0 $3
            sharpite_elevation_done:
            FunctionEnd

            Function {{prefix}}SharpiteElevateAndWait
                ; Use the OS consent path with a fixed set of arguments.
                StrCpy $8 "/AllUsers /SHARPITE_ELEVATED /SHARPITE_ID={{RuntimeText(identity)}}"
                {{(prefix.Length == 0 ? """
                ; ExecShellWait does not return the child's exit code. A new
                ; receipt distinguishes a completed repair from an earlier run.
                System::Call 'ole32::CoCreateGuid(g .r7) i.r6'
                StrCmp $6 0 0 sharpite_elevated_failed
                StrLen $6 $7
                StrCmp $6 38 0 sharpite_elevated_failed
                StrCpy $8 "$8 /SHARPITE_RECEIPT=$7"
                """ : "")}}
                ${If} ${Silent}
                    StrCpy $8 "/S $8"
                ${EndIf}
                ClearErrors
                ExecShellWait "runas" "{{(prefix.Length == 0 ? "$EXEPATH" : $"$INSTDIR\\{Uninstaller}")}}" "$8" SW_SHOWNORMAL
                IfErrors sharpite_elevated_failed
                {{(prefix.Length == 0 ? """
                ReadRegStr $0 HKLM "${OWNER}" "Build"
                ReadRegStr $1 HKLM "${OWNER}" "PendingBuild"
                ReadRegStr $2 HKLM "${OWNER}" "LastSetupReceipt"
                StrCmp $0 "${BUILD}" 0 sharpite_elevated_failed
                StrCmp $2 $7 0 sharpite_elevated_failed
                StrCmp $1 "" sharpite_elevated_done sharpite_elevated_failed
                """ : $$"""
                ; The NSIS uninstaller can detach after copying itself to a temporary directory.
                StrCpy $2 0
                sharpite_uninstall_wait:
                ReadRegStr $0 HKLM "${OWNER}" "Identity"
                ${If} $0 == ""
                ${AndIfNot} ${FileExists} "$INSTDIR\{{Uninstaller}}"
                    Goto sharpite_elevated_done
                ${EndIf}
                IntOp $2 $2 + 1
                IntCmp $2 240 sharpite_elevated_failed 0 sharpite_elevated_failed
                Sleep 250
                Goto sharpite_uninstall_wait
                """)}}
            sharpite_elevated_failed:
                MessageBox MB_OK|MB_ICONSTOP {{text.Get("administratorApproval")}} /SD IDOK
                SetErrorLevel 18
                Abort
            sharpite_elevated_done:
                SetErrorLevel 0
                Abort
            FunctionEnd
            """);
    }

    private static void AppendPathCheck(StringBuilder nsi, string prefix, InstallerMessages text) => nsi.AppendLine($$"""

        Function {{prefix}}CheckPath
            System::Call 'kernel32::GetFileAttributesW(w r10)i.r0'
            ${If} $0 != -1
                IntOp $0 $0 & 0x400
                ${If} $0 != 0
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("unsafePath")}} /SD IDOK
                    SetErrorLevel 1
                    Abort
                ${EndIf}
            ${EndIf}
        FunctionEnd
        """);

    private static void AppendWebView2Prerequisite(StringBuilder nsi, bool machine, bool mixed, bool x86, bool embed,
        bool download, string? minimumVersion, InstallerMessages text)
    {
        nsi.AppendLine($$"""

            Function IsSupportedWebView2Version
                StrCpy $1 0 ; result
                StrCpy $2 0 ; index
                StrCpy $3 0 ; component separators
                StrCpy $4 0 ; digits in the current component
                StrCpy $5 0 ; nonzero digit seen
            """);
        if (minimumVersion is not null)
            nsi.AppendLine("    StrCpy $8 0 ; numeric component\n    StrCpy $9 0 ; first unequal component result");
        nsi.AppendLine("""
            evergreen_version_next:
                StrCpy $6 $0 1 $2
                StrCmp $6 "" evergreen_version_component
                IntOp $2 $2 + 1
                StrCmp $6 "." evergreen_version_component
                IntFmt $7 "%u" $6
                StrCmp $6 $7 0 evergreen_version_done
                IntOp $4 $4 + 1
            """);
        if (minimumVersion is not null)
            nsi.AppendLine("""
                    IntOp $8 $8 * 10
                    IntOp $8 $8 + $7
                    IntCmp $8 65535 0 0 evergreen_version_done
                """);
        nsi.AppendLine("""
                StrCmp $6 "0" evergreen_version_next
                StrCpy $5 1
                Goto evergreen_version_next
            evergreen_version_component:
                StrCmp $4 0 evergreen_version_done
            """);
        if (minimumVersion is not null) AppendMinimumWebView2Comparison(nsi, minimumVersion.Split('.'));
        nsi.AppendLine("""
                StrCmp $6 "" evergreen_version_end
                StrCmp $3 3 evergreen_version_done
                StrCpy $4 0
                IntOp $3 $3 + 1
            """);
        if (minimumVersion is not null) nsi.AppendLine("    StrCpy $8 0");
        nsi.AppendLine("""
                Goto evergreen_version_next
            evergreen_version_end:
                StrCmp $3 3 0 evergreen_version_done
            """);
        if (minimumVersion is not null) nsi.AppendLine("    StrCmp $9 -1 evergreen_version_done");
        nsi.AppendLine($$"""
                StrCpy $1 $5
            evergreen_version_done:
            FunctionEnd

            Function HasWebView2Runtime
                SetRegView 32
                ReadRegStr $0 HKLM "{{WindowsInstallerFiles.WebView2RuntimeKey}}" "pv"
                SetRegView {{(x86 ? 32 : 64)}}
                Call IsSupportedWebView2Version
            """);
        if (!machine || mixed)
            nsi.AppendLine($$"""
                    ${If} $1 != 1
                    {{(mixed ? "${If} $InstallMode == \"CurrentUser\"" : "")}}
                        ReadRegStr $0 HKCU "{{WindowsInstallerFiles.WebView2RuntimeKey}}" "pv"
                        Call IsSupportedWebView2Version
                    {{(mixed ? "${EndIf}" : "")}}
                    ${EndIf}
                """);
        nsi.AppendLine($$"""
            FunctionEnd

            Function EnsureWebView2Runtime
                Call HasWebView2Runtime
                ${If} $1 == 1
                    Return
                ${EndIf}
            """);
        if (!embed && !download)
        {
            nsi.AppendLine($$"""
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("webView2Required")}} /SD IDOK
                    SetErrorLevel 1
                    Abort
                FunctionEnd
                """);
            return;
        }
        string installationStatus = minimumVersion is null ? "webView2Installing" : "webView2InstallingOrUpdating";
        if (mixed && !download)
            nsi.AppendLine("    ${If} $InstallMode == \"AllUsers\"");
        nsi.AppendLine($$"""

                ; GetTokenInformation(TokenElevation) on the actual process, including run-as-administrator.
                System::Call 'advapi32::OpenProcessToken(p -1, i 8, *p .r0) i.r1'
                StrCmp $1 1 0 evergreen_failed
                System::Call 'advapi32::GetTokenInformation(p r0, i 20, *i .r2, i 4, *i .r3) i.r1'
                System::Call 'kernel32::CloseHandle(p r0)'
                StrCmp $1 1 0 evergreen_failed
                StrCmp $3 4 0 evergreen_failed
                StrCpy $R2 $2
            """);
        if (mixed && download)
            nsi.AppendLine("    ${If} $InstallMode == \"AllUsers\"\n        StrCmp $R2 1 0 evergreen_failed\n    ${EndIf}");
        if (machine || (mixed && !download))
            nsi.AppendLine("    StrCmp $R2 1 0 evergreen_failed");
        else
            nsi.AppendLine("    StrCmp $R2 0 evergreen_current_user\n    StrCmp $R2 1 0 evergreen_failed");
        // Validate the native Program Files directory even when the x86 installer runs under WOW64.
        if (x86)
            nsi.AppendLine("    ${If} ${RunningX64}\n        SetRegView 64\n    ${EndIf}");
        nsi.AppendLine($$"""

                ; Require the OS-resolved value and the machine's native Program Files registration to agree.
                ReadRegStr $R4 HKLM "SOFTWARE\Microsoft\Windows\CurrentVersion" "ProgramFilesDir"
            """);
        if (x86)
            nsi.AppendLine("    SetRegView 32\n    ${If} ${RunningX64}\n        StrCmp $R4 $PROGRAMFILES64 0 evergreen_failed\n    ${Else}\n        StrCmp $R4 $PROGRAMFILES32 0 evergreen_failed\n    ${EndIf}");
        nsi.AppendLine($$"""
                StrCmp $R4 "" evergreen_failed
            """);
        if (!x86) nsi.AppendLine("    StrCmp $R4 $PROGRAMFILES64 0 evergreen_failed");
        nsi.AppendLine($$"""
                StrCpy $0 $R4 3
                StrCmp $0 $R4 evergreen_failed
                System::Call 'kernel32::GetDriveTypeW(w r0) i.r1'
                StrCmp $1 3 0 evergreen_failed
                System::Call 'kernel32::GetVolumeInformationW(w r0, p 0, i 0, p 0, p 0, *i .r1, p 0, i 0) i.r2'
                StrCmp $2 1 0 evergreen_failed
                IntOp $1 $1 & 8 ; FILE_PERSISTENT_ACLS
                StrCmp $1 8 0 evergreen_failed
                StrCpy $4 $0 2
                StrCpy $5 $R4
            evergreen_check_ancestor:
                System::Call 'kernel32::GetFileAttributesW(w r5) i.r0'
                StrCmp $0 -1 evergreen_failed
                IntOp $0 $0 & 0x410 ; FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT
                IntCmp $0 0x10 0 evergreen_failed evergreen_failed
                ${GetParent} "$5" $5
                StrCmp $5 "" evergreen_failed
                StrCmp $5 $4 0 evergreen_check_ancestor

                System::Alloc 16
                Pop $0
                StrCmp $0 0 evergreen_failed
                System::Call 'ole32::CoCreateGuid(p r0) i.r1'
                ${If} $1 != 0
                    System::Free $0
                    Goto evergreen_failed
                ${EndIf}
                System::Call 'ole32::StringFromGUID2(p r0, w .r1, i 39) i.r2'
                System::Free $0
                IntCmp $2 39 0 evergreen_failed evergreen_failed
                StrCpy $R1 "$R4\Sharpite-WebView2-$1"

                ; The protected DACL inherits to the executable. Owner Rights suppresses the creator's implicit WRITE_DAC.
                System::Call 'advapi32::ConvertStringSecurityDescriptorToSecurityDescriptorW(w "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;RC;;;OW)", i 1, *p .r0, p 0) i.r1'
                StrCmp $1 1 0 evergreen_failed
                ; This setup uses NSIS's 32-bit Unicode stub (12-byte SECURITY_ATTRIBUTES).
                System::Call '*(i 12, p r0, i 0) p.r1'
                ${If} $1 == 0
                    System::Call 'kernel32::LocalFree(p r0)'
                    Goto evergreen_failed
                ${EndIf}
                System::Call 'kernel32::CreateDirectoryW(w r11, p r1) i.r2'
                System::Free $1
                System::Call 'kernel32::LocalFree(p r0)'
                StrCmp $2 1 0 evergreen_failed
                StrCpy $R0 $R1
            """);
        if (mixed && !download)
            nsi.AppendLine("    ${Else}\n        Goto evergreen_current_user\n    ${EndIf}");
        if (!machine || mixed)
            nsi.AppendLine("    Goto evergreen_extract\n    evergreen_current_user:\n    StrCpy $R2 0\n    InitPluginsDir\n    StrCpy $R0 $PLUGINSDIR\n    StrCmp $R0 \"\" evergreen_failed\n    evergreen_extract:");
        string prerequisiteFile = download ? WebView2DownloadHelper : WebView2Installer;
        nsi.AppendLine($$"""
                ClearErrors
                SetOutPath "$R0"
                IfErrors evergreen_cleanup_failed
                File "/oname={{prerequisiteFile}}" "{{prerequisiteFile}}"
                IfErrors evergreen_cleanup_failed
                DetailPrint {{text.Get(installationStatus)}}
            """);
        if (download)
        {
            nsi.AppendLine($$"""
                    ; Load the private helper by absolute path with only System32 dependency search.
                    System::Call 'kernel32::LoadLibraryExW(w "$R0\{{WebView2DownloadHelper}}", p 0, i 0x800) p.r0'
                    StrCmp $0 0 evergreen_cleanup_failed
                    System::Call 'kernel32::GetProcAddress(p r0, m "SharpiteInstallWebView2Online") p.r1'
                    StrCpy $3 1603
                    ${If} $1 != 0
                        System::Call '::$1(w "$R0") i.r3'
                    ${EndIf}
                    StrCpy $R3 $3
                    System::Call 'kernel32::FreeLibrary(p r0)'
                """);
        }
        else
        {
            nsi.AppendLine($$"""
                    ClearErrors
                    ExecWait '"$R0\{{WebView2Installer}}" /silent /install' $R3
                    IfErrors evergreen_cleanup_failed
                """);
        }
        nsi.AppendLine($$"""
                Call RemoveWebView2Staging
                ${If} $R3 != 0
                    DetailPrint {{text.Get("webView2ExitCode")}}
                    Goto evergreen_failed
                ${EndIf}
                Call HasWebView2Runtime
                StrCmp $1 1 evergreen_done evergreen_failed
            evergreen_cleanup_failed:
                Call RemoveWebView2Staging
            evergreen_failed:
                MessageBox MB_OK|MB_ICONSTOP {{text.Get("webView2InstallationFailed")}} /SD IDOK
                SetErrorLevel 1
                Abort
            evergreen_done:
            FunctionEnd

            Function RemoveWebView2Staging
                SetOutPath "$SYSDIR"
                Delete "$R0\{{prerequisiteFile}}"
                ${If} $R2 == 1
                    RMDir "$R0"
                ${EndIf}
            FunctionEnd
            """);
    }

    private static void AppendMinimumWebView2Comparison(StringBuilder nsi, string[] minimum) => nsi.AppendLine($$"""
            ; Keep parsing after the first unequal component so a malformed pv cannot satisfy the floor.
            StrCmp $9 0 0 evergreen_version_compared
            StrCmp $3 0 evergreen_compare_major
            StrCmp $3 1 evergreen_compare_minor
            StrCmp $3 2 evergreen_compare_build
            IntCmp $8 {{minimum[3]}} evergreen_version_compared evergreen_version_less evergreen_version_more
        evergreen_compare_major:
            IntCmp $8 {{minimum[0]}} evergreen_version_compared evergreen_version_less evergreen_version_more
        evergreen_compare_minor:
            IntCmp $8 {{minimum[1]}} evergreen_version_compared evergreen_version_less evergreen_version_more
        evergreen_compare_build:
            IntCmp $8 {{minimum[2]}} evergreen_version_compared evergreen_version_less evergreen_version_more
        evergreen_version_less:
            StrCpy $9 -1
            Goto evergreen_version_compared
        evergreen_version_more:
            StrCpy $9 1
        evergreen_version_compared:
        """);

    private static void AppendInstall(StringBuilder nsi, WindowsInstallerFiles files, string[] paths, string[] folders,
        string shortcut, string startMenu, string startMenuFolder, string appPath, string identity, bool mixed, bool machine,
        bool x86, CancellationToken token, InstallerMessages text)
    {
        var app = files.Manifest;
        string shortcutId = FileId(files.ShortcutName);
        nsi.AppendLine("\nSection");
        if (mixed)
            nsi.AppendLine($$"""
                ${If} $InstallMode == "AllUsers"
                    SetShellVarContext all
                    StrCpy $InstallParent "{{(files.Target == "x86" ? "$PROGRAMFILES32" : "$PROGRAMFILES64")}}"
                    StrCpy $INSTDIR "$InstallParent\{{RuntimeText(app.Id)}}"
                ${Else}
                    SetShellVarContext current
                    StrCpy $InstallParent "$LOCALAPPDATA\Programs"
                    StrCpy $INSTDIR "$InstallParent\{{RuntimeText(app.Id)}}"
                ${EndIf}
                SetRegView {{(files.Target == "x86" ? 32 : 64)}}
                ReadRegStr $0 HKCU "${OWNER}" "Identity"
                ReadRegStr $1 HKLM "${OWNER}" "Identity"
                ${If} $0 != ""
                ${AndIf} $0 != "{{identity}}"
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("upgradeIdentity")}} /SD IDOK
                    SetErrorLevel 1
                    Abort
                ${EndIf}
                ${If} $1 != ""
                ${AndIf} $1 != "{{identity}}"
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("upgradeIdentity")}} /SD IDOK
                    SetErrorLevel 1
                    Abort
                ${EndIf}
                ${If} $0 != ""
                ${AndIf} $1 != ""
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("bothScopesInstalled")}} /SD IDOK
                    SetErrorLevel 13
                    Abort
                ${EndIf}
                ${If} $0 != ""
                ${AndIf} $InstallMode != "CurrentUser"
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("currentUserScopeExists")}} /SD IDOK
                    SetErrorLevel 14
                    Abort
                ${EndIf}
                ${If} $1 != ""
                ${AndIf} $InstallMode != "AllUsers"
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("machineScopeExists")}} /SD IDOK
                    SetErrorLevel 14
                    Abort
                ${EndIf}
                ReadRegStr $OldBuild ${ROOT} "${OWNER}" "Build"
                ReadRegStr $2 ${ROOT} "${OWNER}" "PendingBuild"
                ${If} $OldBuild != ""
                ${OrIf} $2 != ""
                    ReadRegStr $1 ${ROOT} "${OWNER}" "StartMenuFolder"
                    ${If} $1 == ""
                        StrCpy $1 "{{RuntimeText(app.Id)}}"
                    ${EndIf}
                    ${If} $1 != "{{startMenuFolder}}"
                        MessageBox MB_OK|MB_ICONSTOP {{text.Get("startMenuFolderMismatch")}} /SD IDOK
                        SetErrorLevel 12
                        Abort
                    ${EndIf}
                ${EndIf}
            """);
        if (mixed)
            nsi.AppendLine($$"""
                Call SharpiteIsElevated
                ${If} $InstallMode == "CurrentUser"
                ${AndIf} $0 == -1
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("setupToken")}} /SD IDOK
                    SetErrorLevel 16
                    Abort
                ${ElseIf} $InstallMode == "CurrentUser"
                ${AndIf} $0 == 1
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("setupElevatedCurrentUser")}} /SD IDOK
                    SetErrorLevel 15
                    Abort
                ${ElseIf} $InstallMode == "AllUsers"
                ${AndIf} $0 == -1
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("setupToken")}} /SD IDOK
                    SetErrorLevel 16
                    Abort
                ${ElseIf} $InstallMode == "AllUsers"
                ${AndIf} $0 == 0
                ${AndIf} $ElevationHandoff == 1
                    MessageBox MB_OK|MB_ICONSTOP {{text.Get("setupElevationFailed")}} /SD IDOK
                    SetErrorLevel 17
                    Abort
                ${ElseIf} $InstallMode == "AllUsers"
                ${AndIf} $0 == 0
                    Call SharpiteElevateAndWait
                ${EndIf}
            """);
        AppendSafetyChecks(nsi, app, paths, folders, shortcut, startMenu, "", mixed, machine, x86);
        for (int i = 0; i < paths.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            string path = Destination("$INSTDIR", paths[i]);
            nsi.AppendLine($$"""
                    IfFileExists {{path}} 0 preflight_{{i}}
                    ReadRegStr $0 ${ROOT} "${OWNER}\Files" "{{FileId(paths[i])}}"
                    StrCmp $0 "" unowned
                preflight_{{i}}:
                """);
        }
        nsi.AppendLine($$"""
                IfFileExists {{shortcut}} 0 menu_checked
                ReadRegStr $0 ${ROOT} "${OWNER}\Shortcuts" "{{shortcutId}}"
                StrCmp $0 "" unowned
            menu_checked:
                IfFileExists "$INSTDIR\{{Uninstaller}}" 0 uninstaller_checked
                StrCmp $OldBuild "" unowned
            uninstaller_checked:
            """);
        AppendProtocolPreflight(nsi, app);
        if (files.ChecksWebView2Runtime)
            nsi.AppendLine("    Call EnsureWebView2Runtime");
        if (files.Manifest.Nsis?.InstallerHooks is not null)
        {
            nsi.AppendLine("    !ifmacrodef NSIS_HOOK_PREINSTALL");
            nsi.AppendLine("        !insertmacro NSIS_HOOK_PREINSTALL");
            nsi.AppendLine("    !endif");
        }
        nsi.AppendLine($$"""
                StrCpy $FailureStage 40
                ClearErrors
                WriteRegStr ${ROOT} "${OWNER}" "Identity" "{{identity}}"
                WriteRegStr ${ROOT} "${OWNER}" "PendingBuild" "${BUILD}"
                WriteRegStr ${ROOT} "${OWNER}" "StartMenuFolder" "{{startMenuFolder}}"
                {{(mixed ? "WriteRegStr ${ROOT} \"${OWNER}\" \"InstallLocation\" \"$INSTDIR\"\n                WriteRegStr ${ROOT} \"${OWNER}\" \"InstallMode\" \"$InstallMode\"" : "")}}
                IfErrors failed
            """);
        for (int i = 0; i < paths.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            string path = paths[i];
            int lastSeparator = path.LastIndexOf('\\');
            string directory = lastSeparator >= 0 ? Destination("$INSTDIR", path[..lastSeparator]) : Quote("$INSTDIR");
            string name = path[(lastSeparator + 1)..];
            nsi.AppendLine($$"""
                    StrCpy $FailureStage 41
                    ClearErrors
                    SetOutPath {{directory}}
                    IfErrors failed
                    StrCpy $FailureStage 42
                    File "/oname={{RuntimeText(name)}}" "payload{{Path.DirectorySeparatorChar}}{{SourceName(i)}}"
                    IfErrors failed
                    StrCpy $FailureStage 43
                    WriteRegStr ${ROOT} "${OWNER}\Files" "{{FileId(path)}}" "${BUILD}"
                    IfErrors failed
                """);
        }
        nsi.AppendLine($$"""
                StrCpy $FailureStage 44
                ClearErrors
                SetOutPath "$INSTDIR"
                CreateDirectory "{{startMenu}}"
                CreateShortcut {{shortcut}} {{appPath}}
                IfErrors failed
                WriteRegStr ${ROOT} "${OWNER}\Shortcuts" "{{shortcutId}}" "${BUILD}"
                IfErrors failed
            """);
        nsi.AppendLine("    StrCpy $FailureStage 45");
        AppendAssociations(nsi, files, uninstall: false);
        nsi.AppendLine($$"""
                ${If} $OldBuild != ""
                ${AndIf} $OldBuild != "${BUILD}"
                ${AndIf} ${FileExists} "$INSTDIR\{{Uninstaller}}"
                    StrCpy $FailureStage 46
                    ClearErrors
                    ExecWait '"$INSTDIR\{{Uninstaller}}" /S /SHARPITE_PRUNE _?=$INSTDIR' $0
                    IfErrors failed
                    StrCmp $0 0 +2
                    Goto prune_failed
                ${EndIf}
                StrCpy $FailureStage 47
                ; On ARM64 the emulator can keep the previous image mapped
                ; briefly after ExecWait. Bound retries to this one write.
                StrCpy $0 0
            write_uninstaller:
                ClearErrors
                WriteUninstaller "$INSTDIR\{{Uninstaller}}"
                IfErrors 0 uninstaller_written
                IntOp $0 $0 + 1
                IntCmp $0 40 failed 0 failed
                Sleep 125
                Goto write_uninstaller
            uninstaller_written:
                StrCpy $FailureStage 48
                ClearErrors
                WriteRegStr ${ROOT} "${ARP}" "DisplayName" "{{RuntimeText(app.Name)}}"
                WriteRegStr ${ROOT} "${ARP}" "Publisher" "{{RuntimeText(app.Publisher)}}"
                WriteRegStr ${ROOT} "${ARP}" "DisplayVersion" "{{app.Version}}"
                WriteRegStr ${ROOT} "${ARP}" "DisplayIcon" {{appPath}}
                WriteRegStr ${ROOT} "${ARP}" "InstallLocation" "$INSTDIR"
                WriteRegStr ${ROOT} "${ARP}" "UninstallString" '$\"$INSTDIR\{{Uninstaller}}$\"'
                WriteRegStr ${ROOT} "${ARP}" "QuietUninstallString" '$\"$INSTDIR\{{Uninstaller}}$\" /S'
                WriteRegDWORD ${ROOT} "${ARP}" "NoModify" 1
                WriteRegDWORD ${ROOT} "${ARP}" "NoRepair" 1
                IfErrors failed
                StrCpy $FailureStage 49
                {{(mixed && app.Nsis?.DisplayLanguageSelector == true ? "WriteRegStr ${ROOT} \"${OWNER}\" \"Installer Language\" $LANGUAGE" : "")}}
                WriteRegStr ${ROOT} "${OWNER}" "Build" "${BUILD}"
                IfErrors failed
                StrCpy $FailureStage 50
                DeleteRegValue ${ROOT} "${OWNER}" "PendingBuild"
                IfErrors failed
                {{(files.Manifest.Nsis?.InstallerHooks is not null ? "!ifmacrodef NSIS_HOOK_POSTINSTALL\n                    !insertmacro NSIS_HOOK_POSTINSTALL\n                !endif" : "")}}
                {{(mixed ? """
                ${If} $SetupReceipt != ""
                    StrCpy $FailureStage 51
                    ClearErrors
                    WriteRegStr ${ROOT} "${OWNER}" "LastSetupReceipt" $SetupReceipt
                    IfErrors failed
                ${EndIf}
                """ : "")}}
                Goto done
            unowned:
                MessageBox MB_OK|MB_ICONSTOP {{text.Get("resourceConflict")}} /SD IDOK
                SetErrorLevel 11
                Abort
            prune_failed:
                SetErrorLevel $0
                Abort
            failed:
                MessageBox MB_OK|MB_ICONSTOP {{text.Get("writeFailed")}} /SD IDOK
                SetErrorLevel $FailureStage
                Abort
            done:
            SectionEnd
            """);
    }

    private static void AppendSafetyChecks(StringBuilder nsi, WindowsInstallManifest app, string[] paths, string[] folders,
        string shortcut, string startMenu, string prefix, bool mixed = false, bool machine = false, bool x86 = false)
    {
        string installParent = mixed ? "$InstallParent" : machine ? (x86 ? "$PROGRAMFILES32" : "$PROGRAMFILES64") : "$LOCALAPPDATA\\Programs";
        IEnumerable<string> checkPaths = [Quote(installParent), Quote("$INSTDIR"), Quote("$SMPROGRAMS"), Quote(startMenu), shortcut,
            Destination("$INSTDIR", Uninstaller), .. folders.Concat(paths).Select(path => Destination("$INSTDIR", path))];
        foreach (string path in checkPaths)
            nsi.AppendLine($"    StrCpy $R0 {path}\n    Call {prefix}CheckPath");
    }

    private static void AppendUninstall(StringBuilder nsi, WindowsInstallerFiles files, string[] paths, string[] folders,
        string shortcut, string startMenu, bool mixed, bool machine, bool x86, CancellationToken token, InstallerMessages text)
    {
        nsi.AppendLine("\nSection \"Uninstall\"");
        AppendSafetyChecks(nsi, files.Manifest, paths, folders, shortcut, startMenu, "un.", mixed, machine, x86);
        if (files.Manifest.Nsis?.InstallerHooks is not null)
        {
            nsi.AppendLine("    !ifmacrodef NSIS_HOOK_PREUNINSTALL");
            nsi.AppendLine("        !insertmacro NSIS_HOOK_PREUNINSTALL");
            nsi.AppendLine("    !endif");
        }
        for (int i = 0; i < paths.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            string path = Destination("$INSTDIR", paths[i]);
            string fileId = FileId(paths[i]);
            nsi.AppendLine($$"""
                    ReadRegStr $0 ${ROOT} "${OWNER}\Files" "{{fileId}}"
                    StrCmp $0 "${BUILD}" 0 skip_file_{{i}}
                    IfFileExists {{path}} 0 forget_file_{{i}}
                    ClearErrors
                    Delete {{path}}
                    IfErrors failed
                forget_file_{{i}}:
                    DeleteRegValue ${ROOT} "${OWNER}\Files" "{{fileId}}"
                skip_file_{{i}}:
                """);
        }
        foreach (string folder in folders.Reverse()) nsi.AppendLine($"    RMDir {Destination("$INSTDIR", folder)}");
        string shortcutId = FileId(files.ShortcutName);
        nsi.AppendLine($$"""
                ReadRegStr $0 ${ROOT} "${OWNER}\Shortcuts" "{{shortcutId}}"
                ${If} $0 == "${BUILD}"
                    IfFileExists {{shortcut}} 0 forget_shortcut
                    ClearErrors
                    Delete {{shortcut}}
                    IfErrors failed
                forget_shortcut:
                    DeleteRegValue ${ROOT} "${OWNER}\Shortcuts" "{{shortcutId}}"
                ${EndIf}
                RMDir "{{startMenu}}"
            """);
        AppendAssociations(nsi, files, uninstall: true);
        nsi.AppendLine($$"""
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
                    DeleteRegKey /ifempty ${ROOT} "${OWNER}\Files"
                    DeleteRegKey /ifempty ${ROOT} "${OWNER}\Shortcuts"
                    DeleteRegKey /ifempty ${ROOT} "${OWNER}"
                    Delete "$INSTDIR\{{Uninstaller}}"
                    RMDir "$INSTDIR"
                ${EndIf}
                {{(files.Manifest.Nsis?.InstallerHooks is not null ? "!ifmacrodef NSIS_HOOK_POSTUNINSTALL\n                    !insertmacro NSIS_HOOK_POSTUNINSTALL\n                !endif" : "")}}
                SetErrorLevel 0
                Goto done
            failed:
                MessageBox MB_OK|MB_ICONSTOP {{text.Get("removeFailed")}} /SD IDOK
                SetErrorLevel 34
                Abort
            done:
            SectionEnd
            """);
    }

    private static void AppendProtocolPreflight(StringBuilder nsi, WindowsInstallManifest app)
    {
        foreach (string scheme in app.Schemes ?? [])
        {
            string key = "Software\\Classes\\" + scheme;
            nsi.AppendLine($$"""
                    ReadRegStr $0 ${ROOT} "{{key}}" "SharpiteOwner"
                    ${If} $0 == "{{app.Id}}"
                        ReadRegStr $0 ${ROOT} "{{key}}\shell\open\command" ""
                        ReadRegStr $1 ${ROOT} "{{key}}" "SharpiteCommand"
                        ${If} $0 == ""
                        ${OrIf} $0 != $1
                            Goto unowned
                        ${EndIf}
                    ${Else}
                        ClearErrors
                        EnumRegValue $0 HKCU "{{key}}" 0
                        IfErrors +2
                        Goto unowned
                        ClearErrors
                        EnumRegKey $0 HKCU "{{key}}" 0
                        IfErrors +2
                        Goto unowned
                        ClearErrors
                        EnumRegValue $0 HKLM "{{key}}" 0
                        IfErrors +2
                        Goto unowned
                        ClearErrors
                        EnumRegKey $0 HKLM "{{key}}" 0
                        IfErrors +2
                        Goto unowned
                    ${EndIf}
                """);
        }
    }

    private static void AppendAssociations(StringBuilder nsi, WindowsInstallerFiles files, bool uninstall)
    {
        var app = files.Manifest;
        string executable = "$\\\"$INSTDIR\\" + RuntimeText(app.Executable) + "$\\\"";
        string command = Quote(executable + " $\\\"%1$\\\"");
        string icon = Quote(executable + ",0");
        foreach (string scheme in app.Schemes ?? [])
            AppendClass(nsi, app.Id, "Software\\Classes\\" + scheme, "URL:" + app.Name, command, icon,
                protocol: true, extension: null, progId: null, uninstall);
        foreach (var association in app.FileAssociations ?? [])
            foreach (string extension in association.Extensions)
            {
                string progId = "Sharpite.NSIS." + FileId(app.Id + "." + extension)[..24];
                AppendClass(nsi, app.Id, "Software\\Classes\\" + progId, association.Name, command, icon,
                    protocol: false, extension, progId, uninstall);
            }
        if (app.Schemes is { Length: > 0 } || app.FileAssociations is { Length: > 0 })
            nsi.AppendLine("    System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'");
    }

    private static void AppendClass(StringBuilder nsi, string appId, string key, string name, string command, string icon,
        bool protocol, string? extension, string? progId, bool uninstall)
    {
        if (!uninstall)
        {
            nsi.AppendLine($$"""
                    ClearErrors
                    WriteRegStr ${ROOT} "{{key}}" "" "{{RuntimeText(name)}}"
                    WriteRegStr ${ROOT} "{{key}}" "SharpiteOwner" "{{appId}}"
                    WriteRegStr ${ROOT} "{{key}}" "SharpiteBuild" "${BUILD}"
                    WriteRegStr ${ROOT} "{{key}}" "SharpiteCommand" {{command}}
                    WriteRegStr ${ROOT} "{{key}}\DefaultIcon" "" {{icon}}
                    WriteRegStr ${ROOT} "{{key}}\shell\open\command" "" {{command}}
                """);
            if (protocol) nsi.AppendLine($"    WriteRegStr ${{ROOT}} \"{key}\" \"URL Protocol\" \"\"");
            else nsi.AppendLine($"    WriteRegStr ${{ROOT}} \"Software\\Classes\\.{extension}\\OpenWithProgids\" \"{progId}\" \"\"");
            nsi.AppendLine("    IfErrors failed");
            return;
        }

        nsi.AppendLine($$"""
                ReadRegStr $0 ${ROOT} "{{key}}" "SharpiteOwner"
                ReadRegStr $1 ${ROOT} "{{key}}" "SharpiteBuild"
                ReadRegStr $2 ${ROOT} "{{key}}\shell\open\command" ""
                ${If} $0 == "{{appId}}"
                ${AndIf} $1 == "${BUILD}"
                ${AndIf} $2 == {{command}}
            """);
        if (protocol) nsi.AppendLine($"        DeleteRegValue ${{ROOT}} \"{key}\" \"URL Protocol\"");
        else nsi.AppendLine($$"""
                    DeleteRegValue ${ROOT} "Software\Classes\.{{extension}}\OpenWithProgids" "{{progId}}"
                    DeleteRegKey /ifempty ${ROOT} "Software\Classes\.{{extension}}\OpenWithProgids"
                """);
        nsi.AppendLine($$"""
                    DeleteRegValue ${ROOT} "{{key}}" "SharpiteBuild"
                    DeleteRegValue ${ROOT} "{{key}}" "SharpiteOwner"
                    DeleteRegValue ${ROOT} "{{key}}" "SharpiteCommand"
                    DeleteRegValue ${ROOT} "{{key}}" ""
                    DeleteRegValue ${ROOT} "{{key}}\DefaultIcon" ""
                    DeleteRegValue ${ROOT} "{{key}}\shell\open\command" ""
                    DeleteRegKey /ifempty ${ROOT} "{{key}}\shell\open\command"
                    DeleteRegKey /ifempty ${ROOT} "{{key}}\shell\open"
                    DeleteRegKey /ifempty ${ROOT} "{{key}}\shell"
                    DeleteRegKey /ifempty ${ROOT} "{{key}}\DefaultIcon"
                    DeleteRegKey /ifempty ${ROOT} "{{key}}"
                ${EndIf}
            """);
    }
}
