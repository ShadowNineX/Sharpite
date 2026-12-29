using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace Sharpite.Cli;

internal sealed record WindowsInstallManifest(string Id, string Name, string Publisher, string Version,
    string Executable, Guid? UpgradeCode = null, string Scope = "currentUser", string? Icon = null,
    string[]? Schemes = null, FileAssociation[]? FileAssociations = null, WindowsWebView2Installer? WebView2 = null,
    WindowsNsisOptions? Nsis = null, WindowsMsiOptions? Msi = null);

internal sealed record WindowsMsiOptions(string Culture = "en-US", WindowsMsiMessages? Messages = null);

internal sealed record WindowsMsiMessages(string? Downgrade = null, string? CurrentUserOnly = null,
    string? AllUsersOnly = null, string? WebView2Required = null, string? SameVersionOtherLanguage = null);

internal sealed record WindowsNsisOptions(string? HeaderImage = null, string? SidebarImage = null, string? LicenseFile = null,
    string[]? Languages = null, bool DisplayLanguageSelector = false, string? StartMenuFolder = null,
    string? InstallerIcon = null, string? UninstallerIcon = null, string? Compression = null,
    string? InstallerHooks = null, string? InstallMode = null, string? UninstallerHeaderImage = null,
    JsonElement? CustomLanguageFiles = null);

internal sealed record WindowsWebView2Installer(string Mode = "skip", string? Installer = null, string? Sha256 = null,
    string? MinimumVersion = null);

/// <summary>Validates and stages input shared by the Windows installer builders.</summary>
internal sealed class WindowsInstallerFiles(WindowsInstallManifest manifest, string source, DirectoryInfo staging,
    string payload, string target, IReadOnlyList<string> relativeFiles, string? icon, string? webView2Installer,
    string? webView2MinimumVersion, string? authoringDestination = null) : IDisposable
{
    internal const string WebView2RuntimeKey = @"Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };

    internal WindowsInstallManifest Manifest { get; } = manifest;
    internal string? AuthoringDestination { get; } = authoringDestination;
    internal string StagingDirectory => staging.FullName;
    internal string PayloadDirectory { get; } = payload;
    internal string Target { get; } = target;
    internal IReadOnlyList<string> RelativeFiles { get; } = relativeFiles;
    internal string? IconPath { get; } = icon;
    internal string? WebView2InstallerPath { get; } = webView2Installer;
    internal string? WebView2MinimumVersion { get; } = webView2MinimumVersion;
    internal bool DownloadsWebView2Bootstrapper => Manifest.WebView2?.Mode == "downloadBootstrapper";
    internal bool ChecksWebView2Runtime => DownloadsWebView2Bootstrapper ||
        WebView2InstallerPath is not null || WebView2MinimumVersion is not null;
    internal string ShortcutName => IsWindowsLeaf(Manifest.Name) ? Manifest.Name : Manifest.Id;

    private bool ownsStaging = true;

    internal static WindowsInstallManifest ReadManifest(string manifestPath) =>
        JsonSerializer.Deserialize<WindowsInstallManifest>(File.ReadAllText(manifestPath), BundleFiles.ManifestJson) ??
        throw new InvalidDataException("Expected a Windows installer manifest object.");

    internal static Guid RequireMsiUpgradeCode(WindowsInstallManifest manifest) =>
        manifest.UpgradeCode is { } code && code != Guid.Empty ? code :
        throw new ArgumentException("Set a nonempty upgradeCode in the Windows installer manifest and reuse it across MSI releases.");

    internal static WindowsInstallerFiles Stage(string input, string manifestPath, CancellationToken token,
        string? authoringOutput = null)
    {
        var application = ReadManifest(manifestPath);
        Validate(application);
        application = NormalizeMsiOptions(application);
        var minimum = NormalizeWebView2MinimumVersion(application.WebView2?.MinimumVersion);
        var publish = BundleFiles.ResolveDirectory(Path.GetFullPath(input));
        if (!Directory.Exists(publish)) throw new DirectoryNotFoundException($"Published app directory '{publish}' was not found.");
        var destination = authoringOutput is null ? null : ResolveAuthoringDestination(publish, authoringOutput);
        var staging = destination is null
            ? Directory.CreateTempSubdirectory("sharpite-windows-installer-")
            : Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(destination)!, $".sharpite-authoring-{Guid.NewGuid():N}"));
        try
        {
            var manifestDirectory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
            var prerequisite = StageWebView2Installer(application.WebView2, publish, staging.FullName, manifestDirectory, token);
            var payload = Directory.CreateDirectory(Path.Combine(staging.FullName, "payload")).FullName;
            List<string> files = [];
            CopyTree(publish, payload, "", files, token);
            var executable = files.FirstOrDefault(name => name.Equals(application.Executable, StringComparison.OrdinalIgnoreCase));
            if (executable is null)
                throw new FileNotFoundException($"Published apphost '{application.Executable}' was not found at the top level.");
            application = application with { Executable = executable };
            var target = ReadTarget(Path.Combine(payload, executable), isLibrary: false);
            if (files.FirstOrDefault(name => name.Equals("sharpite_native.dll", StringComparison.OrdinalIgnoreCase)) is { } adapter &&
                ReadTarget(Path.Combine(payload, adapter), isLibrary: true) != target)
                throw new InvalidDataException("The Sharpite adapter and apphost must target the same Windows architecture.");
            string? stagedIcon = null;
            if (application.Icon is { } icon)
            {
                var path = Path.GetFullPath(icon, manifestDirectory);
                if (!Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Use an ICO file for the installer icon.");
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new ArgumentException("The installer icon must be a regular file.");
                stagedIcon = Path.Combine(staging.FullName, "product.ico");
                CopyFile(path, stagedIcon);
            }
            return new(application, publish, staging, payload, target, files, stagedIcon, prerequisite, minimum, destination);
        }
        catch
        {
            staging.Delete(recursive: true);
            throw;
        }
    }

    private static string ResolveAuthoringDestination(string source, string requested)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested));
        if (Path.Exists(path)) throw new IOException($"Authoring destination already exists at '{path}'.");
        var parent = BundleFiles.ResolveDirectory(Path.GetDirectoryName(path) ??
            throw new ArgumentException("Choose a new directory for the authoring export."));
        var destination = Path.Combine(parent, Path.GetFileName(path));
        BundleFiles.RequireOutside(source, destination);
        if (Path.Exists(destination)) throw new IOException($"Authoring destination already exists at '{destination}'.");
        Directory.CreateDirectory(parent);
        return destination;
    }

    internal string AuthoringSource(string path)
    {
        if (AuthoringDestination is null) return path;
        var relative = Path.GetRelativePath(StagingDirectory, path);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative))
            throw new InvalidDataException("A WiX source file is outside the staged authoring directory.");
        return relative;
    }

    internal void PublishAuthoring()
    {
        var destination = AuthoringDestination ?? throw new InvalidOperationException("No authoring export was requested.");
        BundleFiles.RequireOutside(source, destination);
        BundleFiles.RequireOutside(StagingDirectory, destination);
        Directory.Move(StagingDirectory, destination);
        ownsStaging = false;
    }

    private static string? NormalizeWebView2MinimumVersion(string? value)
    {
        if (value is null) return null;
        if (!value.All(character => char.IsAsciiDigit(character) || character == '.') ||
            !Version.TryParse(value, out var version) || version.Revision < 0 || version == new Version(0, 0, 0, 0) ||
            version.Major > ushort.MaxValue || version.Minor > ushort.MaxValue || version.Build > ushort.MaxValue ||
            version.Revision > ushort.MaxValue)
            throw new ArgumentException("Set webView2.minimumVersion to a positive four-part version with components from 0 to 65535.");
        return version.ToString(4);
    }

    private static WindowsInstallManifest NormalizeMsiOptions(WindowsInstallManifest manifest)
    {
        if (manifest.Msi is not { } settings) return manifest;
        if (string.IsNullOrWhiteSpace(settings.Culture) || settings.Culture.Length > 85 ||
            settings.Culture.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
            throw new ArgumentException("Set msi.culture to a specific Windows installer culture such as en-US.");

        CultureInfo culture;
        try { culture = CultureInfo.GetCultureInfo(settings.Culture); }
        catch (CultureNotFoundException ex) { throw new ArgumentException("Unknown msi.culture.", ex); }
        if (culture.IsNeutralCulture || culture.LCID is <= 127 or 4096 or > short.MaxValue ||
            !culture.Name.Equals(settings.Culture, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Set msi.culture to a specific Windows culture with a numeric installer language ID.");
        if (settings.Messages is { } messages)
        {
            ValidateMsiMessage(messages.Downgrade, "downgrade");
            ValidateMsiMessage(messages.CurrentUserOnly, "currentUserOnly");
            ValidateMsiMessage(messages.AllUsersOnly, "allUsersOnly");
            ValidateMsiMessage(messages.WebView2Required, "webView2Required");
            ValidateMsiMessage(messages.SameVersionOtherLanguage, "sameVersionOtherLanguage");
        }
        return manifest with { Msi = settings with { Culture = culture.Name } };
    }

    private static void ValidateMsiMessage(string? text, string field)
    {
        if (text is null) return;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 255 || text.Any(char.IsControl))
            throw new ArgumentException($"Use 1 to 255 display characters in msi.messages.{field}.");
        try { XmlConvert.VerifyXmlChars(text); }
        catch (XmlException ex) { throw new ArgumentException($"Invalid text in msi.messages.{field}.", ex); }
    }

    internal string StageWebView2MsiHelper() =>
        StageWebView2Helper(Target, "sharpite_msi_webview2.dll", "MSI WebView2 version checker");

    internal string StageWebView2NsisHelper(string fileName) =>
        StageWebView2Helper("x86", fileName, "NSIS WebView2 bootstrapper helper");

    private string StageWebView2Helper(string target, string fileName, string description)
        => StageWebView2Resource("MsiWebView2", target, fileName, description, isLibrary: true);

    internal string StageWebView2MsiLauncher() =>
        StageWebView2Resource("MsiEvergreen", Target, "sharpite_msi_evergreen.exe",
            "MSI Evergreen bootstrapper launcher", isLibrary: false);

    private string StageWebView2Resource(string resource, string target, string fileName, string description, bool isLibrary)
    {
        using var source = typeof(WindowsInstallerFiles).Assembly.GetManifestResourceStream($"Sharpite.{resource}.{target}") ??
            throw new InvalidOperationException($"This Sharpite CLI build is missing the {description} for win-{target}. " +
                "Use the packaged CLI or build the matching Windows native artifacts before building the CLI from source.");
        var helper = Path.Combine(StagingDirectory, fileName);
        using (var file = new FileStream(helper, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            source.CopyTo(file);
        if (ReadTarget(helper, isLibrary) != target)
            throw new InvalidDataException($"The {description} does not match its required win-{target} architecture.");
        return helper;
    }

    private static string? StageWebView2Installer(WindowsWebView2Installer? settings, string publish, string staging,
        string manifestDirectory, CancellationToken token)
    {
        if (settings is null or { Mode: "skip", Installer: null, Sha256: null }) return null;
        if (settings.Mode == "downloadBootstrapper")
        {
            if (settings.Installer is not null || settings.Sha256 is not null)
                throw new ArgumentException("Omit installer and sha256 in webView2 downloadBootstrapper mode.");
            return null;
        }
        if (settings.Mode is not ("embeddedBootstrapper" or "offlineInstaller"))
            throw new ArgumentException("Choose webView2.mode 'skip', 'downloadBootstrapper', 'embeddedBootstrapper' or 'offlineInstaller'. " +
                "Omit installer and sha256 in skip mode.");
        if (string.IsNullOrWhiteSpace(settings.Installer) || settings.Sha256 is not { Length: 64 } digest ||
            !digest.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Set webView2.installer to the Microsoft Evergreen installer and webView2.sha256 to its 64-digit SHA-256 digest.");

        var path = Path.GetFullPath(settings.Installer, manifestDirectory);
        path = Path.Combine(BundleFiles.ResolveDirectory(Path.GetDirectoryName(path)!), Path.GetFileName(path));
        var relative = Path.GetRelativePath(publish, path);
        if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Keep the WebView2 prerequisite outside the application publish directory so it is only embedded in the installer.");
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            new FileInfo(path).Length == 0)
            throw new ArgumentException("The WebView2 prerequisite must be a regular Windows installer executable.");

        token.ThrowIfCancellationRequested();
        var staged = Path.Combine(staging, "webview2-evergreen.exe");
        CopyFile(path, staged);
        using var file = File.OpenRead(staged);
        if (!Convert.ToHexString(SHA256.HashData(file)).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The WebView2 prerequisite does not match webView2.sha256.");
        token.ThrowIfCancellationRequested();
        file.Position = 0;
        try
        {
            using var image = new PEReader(file);
            var headers = image.PEHeaders;
            if (headers.PEHeader is null || headers.CoffHeader.Characteristics.HasFlag(Characteristics.Dll) ||
                headers.CoffHeader.Machine is not (Machine.I386 or Machine.Amd64 or Machine.Arm64))
                throw new BadImageFormatException();
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidDataException("The WebView2 prerequisite must be a Windows installer executable for x86, x64 or ARM64.", ex);
        }
        return staged;
    }

    internal string ResolveDestination(string? output, string extension, string suffix = "")
    {
        var requested = Path.GetFullPath(output ?? $"{Manifest.Id}-{Manifest.Version}-{Target}{suffix}{extension}");
        var parent = BundleFiles.ResolveDirectory(Path.GetDirectoryName(requested)!);
        return BundleFiles.ResolveDestination(source, Path.Combine(parent, Path.GetFileName(requested)), extension);
    }

    internal static void CopyTree(string source, string destination, string relative, List<string> files,
        CancellationToken token)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFileSystemEntries(source).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (!IsWindowsLeaf(name) || !names.Add(name))
                throw new InvalidDataException($"Publish path '{Path.Combine(relative, name)}' is invalid or ambiguous on Windows.");
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException($"Cannot package linked or special path '{path}'.");
            var target = Path.Combine(destination, name);
            var entry = Path.Combine(relative, name);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                Directory.CreateDirectory(target);
                CopyTree(path, target, entry, files, token);
            }
            else
            {
                CopyFile(path, target);
                files.Add(entry);
            }
        }
    }

    internal static void CopyFile(string source, string destination)
    {
        File.Copy(source, destination);
        if (!OperatingSystem.IsWindows()) return;
        var attributes = File.GetAttributes(destination);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
    }

    internal static string ReadTarget(string path, bool isLibrary)
    {
        using var file = File.OpenRead(path);
        using var image = new PEReader(file);
        var headers = image.PEHeaders;
        if (headers.PEHeader is null || headers.CoffHeader.Characteristics.HasFlag(Characteristics.Dll) != isLibrary)
            throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a Windows {(isLibrary ? "library" : "apphost executable")}.");
        // An AnyCPU managed executable uses the x86 PE machine value but may run as 64-bit.
        if (headers.CoffHeader.Machine == Machine.I386 && headers.CorHeader is { } clr &&
            clr.Flags.HasFlag(CorFlags.ILOnly) && !clr.Flags.HasFlag(CorFlags.Requires32Bit))
            throw new InvalidDataException($"'{Path.GetFileName(path)}' must be an x86-specific image, not AnyCPU.");
        return headers.CoffHeader.Machine switch
        {
            Machine.I386 => "x86",
            Machine.Amd64 => "x64",
            Machine.Arm64 => "arm64",
            _ => throw new InvalidDataException($"'{Path.GetFileName(path)}' must target win-x86, win-x64 or win-arm64.")
        };
    }

    internal static bool IsWindowsLeaf(string name) =>
        name.Length is > 0 and <= 255 && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) &&
        !ReservedNames.Contains(name.Split('.', 2)[0].TrimEnd(' '));

    internal static string? ValidateStartMenuFolder(string? folder)
    {
        if (folder is not null && !IsWindowsLeaf(folder))
            throw new ArgumentException("Set nsis.startMenuFolder to one nonempty Windows path segment.");
        return folder;
    }

    private static void Validate(WindowsInstallManifest application)
    {
        if (!Regex.IsMatch(application.Id, @"\A[A-Za-z0-9][A-Za-z0-9._-]{1,79}\z", RegexOptions.NonBacktracking) || !IsWindowsLeaf(application.Id))
            throw new ArgumentException("Use a stable Windows installer ID with 2 to 80 letters, digits, dots, underscores or hyphens.");
        ValidateDisplay(application.Name, "name");
        ValidateDisplay(application.Publisher, "publisher");
        if (!Regex.IsMatch(application.Version, @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.NonBacktracking) ||
            !Version.TryParse(application.Version, out var version) ||
            version.Major > 255 || version.Minor > 255 || version.Build > 65535)
            throw new ArgumentException("Use a three-part Windows package version from 0.0.0 through 255.255.65535.");
        if (!IsWindowsLeaf(application.Executable) || !application.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use the published Windows apphost filename for executable.");
        if (application.UpgradeCode == Guid.Empty) throw new ArgumentException("Use a nonempty MSI upgradeCode.");
        if (application.Scope is not ("currentUser" or "perMachine"))
            throw new ArgumentException("Choose currentUser or perMachine for the installer scope.");
        ValidateStartMenuFolder(application.Nsis?.StartMenuFolder);
        if (application.Nsis?.InstallMode is { } installMode && installMode is not ("currentUser" or "perMachine" or "both"))
            throw new ArgumentException("Choose nsis.installMode currentUser, perMachine or both.");
        var schemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scheme in application.Schemes ?? [])
            if (scheme is null || !Uri.CheckSchemeName(scheme) || !schemes.Add(scheme))
                throw new ArgumentException("Use unique URI scheme names in schemes.");
        FileAssociation.ValidateAll(application.FileAssociations);
    }

    private static void ValidateDisplay(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 120 || value.Any(char.IsControl))
            throw new ArgumentException($"Use 1 to 120 display characters in installer {field}.");
    }

    public void Dispose()
    {
        if (ownsStaging) staging.Delete(recursive: true);
    }
}
