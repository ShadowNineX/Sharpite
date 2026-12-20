using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sharpite.Cli;

internal sealed record WindowsInstallManifest(string Id, string Name, string Publisher, string Version,
    string Executable, Guid? UpgradeCode = null, string Scope = "currentUser", string? Icon = null,
    string[]? Schemes = null, FileAssociation[]? FileAssociations = null);

/// <summary>Validates and stages input shared by the Windows installer builders.</summary>
internal sealed class WindowsInstallerFiles(WindowsInstallManifest manifest, string source, DirectoryInfo staging,
    string payload, string target, IReadOnlyList<string> relativeFiles, string? icon) : IDisposable
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };

    internal WindowsInstallManifest Manifest { get; } = manifest;
    internal string StagingDirectory => staging.FullName;
    internal string PayloadDirectory { get; } = payload;
    internal string Target { get; } = target;
    internal IReadOnlyList<string> RelativeFiles { get; } = relativeFiles;
    internal string? IconPath { get; } = icon;
    internal string ShortcutName => IsWindowsLeaf(Manifest.Name) ? Manifest.Name : Manifest.Id;

    internal static WindowsInstallerFiles Stage(string input, string manifestPath, CancellationToken token)
    {
        var application = JsonSerializer.Deserialize<WindowsInstallManifest>(
            File.ReadAllText(manifestPath), BundleFiles.ManifestJson) ??
            throw new InvalidDataException("Expected a Windows installer manifest object.");
        Validate(application);
        var publish = BundleFiles.ResolveDirectory(Path.GetFullPath(input));
        if (!Directory.Exists(publish)) throw new DirectoryNotFoundException($"Published app directory '{publish}' was not found.");
        var staging = Directory.CreateTempSubdirectory("sharpite-windows-installer-");
        try
        {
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
                var path = Path.GetFullPath(icon, Path.GetDirectoryName(Path.GetFullPath(manifestPath))!);
                if (!Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Use an ICO file for the installer icon.");
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new ArgumentException("The installer icon must be a regular file.");
                stagedIcon = Path.Combine(staging.FullName, "product.ico");
                CopyFile(path, stagedIcon);
            }
            return new(application, publish, staging, payload, target, files, stagedIcon);
        }
        catch
        {
            staging.Delete(recursive: true);
            throw;
        }
    }

    internal string ResolveDestination(string? output, string extension, string suffix = "")
    {
        var requested = Path.GetFullPath(output ?? $"{Manifest.Id}-{Manifest.Version}-{Target}{suffix}{extension}");
        var parent = BundleFiles.ResolveDirectory(Path.GetDirectoryName(requested)!);
        return BundleFiles.ResolveDestination(source, Path.Combine(parent, Path.GetFileName(requested)), extension);
    }

    private static void CopyTree(string source, string destination, string relative, List<string> files,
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

    private static void CopyFile(string source, string destination)
    {
        File.Copy(source, destination);
        if (!OperatingSystem.IsWindows()) return;
        var attributes = File.GetAttributes(destination);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
    }

    private static string ReadTarget(string path, bool isLibrary)
    {
        using var file = File.OpenRead(path);
        using var image = new PEReader(file);
        var headers = image.PEHeaders;
        if (headers.PEHeader is null || headers.CoffHeader.Characteristics.HasFlag(Characteristics.Dll) != isLibrary)
            throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a Windows {(isLibrary ? "library" : "apphost executable")}.");
        return headers.CoffHeader.Machine switch
        {
            Machine.Amd64 => "x64",
            Machine.Arm64 => "arm64",
            _ => throw new InvalidDataException($"'{Path.GetFileName(path)}' must target win-x64 or win-arm64.")
        };
    }

    private static bool IsWindowsLeaf(string name) =>
        name.Length is > 0 and <= 255 && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) &&
        !ReservedNames.Contains(name.Split('.', 2)[0].TrimEnd(' '));

    private static void Validate(WindowsInstallManifest application)
    {
        if (!Regex.IsMatch(application.Id, @"\A[A-Za-z0-9][A-Za-z0-9._-]{1,79}\z") || !IsWindowsLeaf(application.Id))
            throw new ArgumentException("Use a stable Windows installer ID with 2 to 80 letters, digits, dots, underscores or hyphens.");
        ValidateDisplay(application.Name, "name");
        ValidateDisplay(application.Publisher, "publisher");
        if (!Regex.IsMatch(application.Version, @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z") ||
            !Version.TryParse(application.Version, out var version) ||
            version.Major > 255 || version.Minor > 255 || version.Build > 65535)
            throw new ArgumentException("Use a three-part Windows package version from 0.0.0 through 255.255.65535.");
        if (!IsWindowsLeaf(application.Executable) || !application.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use the published Windows apphost filename for executable.");
        if (application.UpgradeCode == Guid.Empty) throw new ArgumentException("Use a nonempty MSI upgradeCode.");
        if (application.Scope is not ("currentUser" or "perMachine"))
            throw new ArgumentException("Choose currentUser or perMachine for the installer scope.");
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

    public void Dispose() => staging.Delete(recursive: true);
}
