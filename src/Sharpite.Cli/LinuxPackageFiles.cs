using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Sharpite.Cli;

internal enum LinuxPackageArchitecture { X64, Arm64 }

internal sealed record LinuxApplicationFiles(string Package, string Name, string Executable,
    string? Icon, string[]? Schemes, string[]? MimeTypes, FileAssociation[]? FileAssociations)
{
    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Executable);
        if (!Regex.IsMatch(Executable, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use the published apphost filename for executable.");
        LinuxPackageFiles.ValidateLine(Name, "name");
        if (Schemes?.Any(scheme => scheme is null || !Uri.CheckSchemeName(scheme)) == true)
            throw new ArgumentException("Use valid URI scheme names in schemes.");
        if (MimeTypes?.Any(type => type is null || !FileAssociation.IsMimeType(type)) == true)
            throw new ArgumentException("Use MIME type names such as text/plain in mimeTypes.");
        FileAssociation.ValidateAll(FileAssociations);
    }
}

internal static class LinuxPackageFiles
{
    internal static readonly int[] IconSizes = [16, 24, 32, 48, 64, 128, 256, 512, 1024];
    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
        // Installed public package assets use 0644; only the owner can write.
        UnixFileMode.GroupRead | UnixFileMode.OtherRead; // sonda-ignore: cs/world-permissions
    // Installed executable bits are intentional for public package binaries.
    private const UnixFileMode ExecuteMode = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute; // sonda-ignore: cs/world-permissions

    internal static void ValidateLine(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || value != value.Trim())
            throw new ArgumentException($"Use a nonempty single line without surrounding whitespace for {field}.");
    }

    internal static LinuxPackageArchitecture ReadPublishArchitecture(string source, string executable)
    {
        RefuseLink(source);
        var architecture = ReadArchitecture(Path.Combine(source, executable));
        var adapter = Path.Combine(source, "libsharpite_native.so");
        if (File.Exists(adapter) && ReadArchitecture(adapter) != architecture)
            throw new InvalidDataException("The Sharpite adapter and application executable must target the same Linux architecture.");
        return architecture;
    }

    internal static LinuxPackageArchitecture ReadArchitecture(string path)
    {
        RefuseLink(path);
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[20];
        if (file.Length < header.Length) throw new InvalidDataException($"'{path}' is not a Linux ELF binary.");
        file.ReadExactly(header);
        if (header[0] != 0x7f || !header[1..4].SequenceEqual("ELF"u8) || header[4] != 2 || header[5] != 1)
            throw new InvalidDataException($"'{path}' must be a 64-bit little-endian Linux ELF binary.");
        return BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) switch
        {
            62 => LinuxPackageArchitecture.X64,
            183 => LinuxPackageArchitecture.Arm64,
            _ => throw new InvalidDataException($"'{path}' must target linux-x64 or linux-arm64.")
        };
    }

    [SupportedOSPlatform("linux")]
    internal static void Stage(string root, string source, string manifestDirectory, LinuxApplicationFiles application,
        CancellationToken token, bool relocatable = false)
    {
        var installed = Path.Combine(root, "usr/lib", application.Package);
        CopyPublish(source, installed, token);
        File.SetUnixFileMode(Path.Combine(installed, application.Executable), FileMode | ExecuteMode);
        var bin = Directory.CreateDirectory(Path.Combine(root, "usr/bin")).FullName;
        File.CreateSymbolicLink(Path.Combine(bin, application.Package), $"../lib/{application.Package}/{application.Executable}");
        var associations = (application.MimeTypes ?? []).Concat((application.FileAssociations ?? []).Select(item => item.MimeType))
            .Concat((application.Schemes ?? []).Select(scheme => $"x-scheme-handler/{scheme.ToLowerInvariant()}"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string argument = application.FileAssociations is { Length: > 0 } ?
            (application.Schemes is { Length: > 0 } ? " %U" : " %F") : associations.Length > 0 ? " %u" : "";
        List<string> desktop =
        [
            "[Desktop Entry]", "Type=Application", $"Name={application.Name.Replace("\\", "\\\\", StringComparison.Ordinal)}",
            $"Exec={(relocatable ? "" : "/usr/bin/")}{application.Package}{argument}", "Terminal=false", "Categories=Utility;"
        ];
        if (associations.Length > 0) desktop.Add($"MimeType={string.Join(';', associations)};");
        if (application.Icon is not null)
        {
            var icon = Path.TrimEndingDirectorySeparator(Path.GetFullPath(application.Icon, manifestDirectory));
            RefuseLink(icon);
            var icons = Directory.CreateDirectory(Path.Combine(root, "usr/share/pixmaps")).FullName;
            var target = Path.Combine(icons, application.Package + ".png");
            if (Directory.Exists(icon))
            {
                if (Path.GetFileName(icon) != "hicolor")
                    throw new ArgumentException("Use a generated hicolor directory or a PNG file for icon.");
                RefusePathLinks(icon);
                string? preferred = null, largest = null;
                var entries = Directory.EnumerateFileSystemEntries(icon).ToHashSet(StringComparer.Ordinal);
                foreach (var size in IconSizes)
                {
                    token.ThrowIfCancellationRequested();
                    var directory = Path.Combine(icon, $"{size}x{size}");
                    if (!entries.Contains(directory)) continue;
                    RefuseLink(directory);
                    var apps = Path.Combine(directory, "apps");
                    RefuseLink(apps);
                    var sourceIcon = Path.Combine(apps, application.Package + ".png");
                    RefuseLink(sourceIcon);
                    if (Directory.Exists(sourceIcon)) throw new InvalidDataException("Expected a PNG icon file.");
                    var destination = Path.Combine(root, "usr/share/icons/hicolor", $"{size}x{size}", "apps");
                    Directory.CreateDirectory(destination);
                    var staged = Path.Combine(destination, application.Package + ".png");
                    File.Copy(sourceIcon, staged);
                    File.SetUnixFileMode(staged, FileMode);
                    // Prefer 256px for pixmaps and AppImage's root icon; otherwise use the largest available.
                    if (size == 256) preferred = staged;
                    largest = staged;
                }
                if (largest is null) throw new InvalidDataException("No matching generated hicolor icons found for the package name.");
                File.Copy(preferred ?? largest, target);
            }
            else
            {
                if (Path.GetExtension(icon) != ".png") throw new ArgumentException("Use a generated hicolor directory or a PNG file for icon.");
                File.Copy(icon, target);
            }
            File.SetUnixFileMode(target, FileMode);
            desktop.Add($"Icon={application.Package}");
        }
        var applications = Directory.CreateDirectory(Path.Combine(root, "usr/share/applications")).FullName;
        WriteMetadata(Path.Combine(applications, application.Package + ".desktop"), desktop);
        if (application.FileAssociations is { Length: > 0 } fileTypes)
        {
            // XML namespace identifier, not a network request.
            XNamespace mime = "http://www.freedesktop.org/standards/shared-mime-info"; // sonda-ignore: cs/cleartext-url
            var types = new XDocument(new XElement(mime + "mime-info", fileTypes.Select(item =>
                new XElement(mime + "mime-type", new XAttribute("type", item.MimeType),
                    new XElement(mime + "comment", item.Name),
                    item.Extensions.Select(extension => new XElement(mime + "glob",
                        new XAttribute("pattern", "*." + extension.ToLowerInvariant())))))));
            var directory = Directory.CreateDirectory(Path.Combine(root, "usr/share/mime/packages")).FullName;
            var path = Path.Combine(directory, application.Package + ".xml");
            types.Save(path);
            File.SetUnixFileMode(path, FileMode);
        }
    }

    [SupportedOSPlatform("linux")]
    internal static void NormalizeDirectoryModes(string root)
    {
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Prepend(root))
            File.SetUnixFileMode(directory, FileMode | ExecuteMode);
    }

    [SupportedOSPlatform("linux")]
    private static void CopyPublish(string source, string destination, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var attributes = RefuseLink(path);
            var target = Path.Combine(destination, Path.GetFileName(path));
            if (attributes.HasFlag(FileAttributes.Directory)) CopyPublish(path, target, token);
            else
            {
                File.Copy(path, target);
                var executables = File.GetUnixFileMode(path) & ExecuteMode;
                File.SetUnixFileMode(target, FileMode | executables);
            }
        }
    }

    private static FileAttributes RefuseLink(string path)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException($"Refusing package input link '{path}'.");
        return attributes;
    }

    private static void RefusePathLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            RefuseLink(current);
    }

    [SupportedOSPlatform("linux")]
    internal static void WriteMetadata(string path, IEnumerable<string> lines)
    {
        File.WriteAllLines(path, lines);
        File.SetUnixFileMode(path, FileMode);
    }
}
