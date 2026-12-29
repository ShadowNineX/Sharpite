using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Sharpite.Cli;

/// <summary>Assembles macOS application bundles and wraps completed bundles in a disk image.</summary>
internal sealed class MacBundle(ProcessRunner processes)
{
    // Executable permission mask for installed application binaries.
    private const UnixFileMode Executable = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute; // sonda-ignore: cs/world-permissions
    private const UnixFileMode SpecialModes = UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit;
    private sealed record Manifest(string Identifier, string Name, string Executable, string Version,
        string? BuildVersion = null, string? MinimumSystemVersion = null, string? Icon = null,
        string[]? Schemes = null, string? InfoPlist = null, string[]? Resources = null,
        FileAssociation[]? FileAssociations = null, JsonElement? ResourceFiles = null);

    internal Task<int> BuildAsync(string input, string manifestPath, string? output, CancellationToken token)
    {
        if (OperatingSystem.IsMacOS()) return Task.FromResult(Assemble(input, manifestPath, output, token));
        if (OperatingSystem.IsLinux()) return Task.FromResult(Assemble(input, manifestPath, output, token));
        throw new PlatformNotSupportedException("Assembling a macOS app bundle requires macOS or Linux to preserve executable permissions.");
    }

    [SupportedOSPlatform("macos"), SupportedOSPlatform("linux")]
    private static int Assemble(string input, string manifestPath, string? output, CancellationToken token)
    {
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), BundleFiles.ManifestJson)
            ?? throw new InvalidDataException("Expected a macOS application manifest object.");
        Validate(manifest);
        var source = BundleFiles.ResolveDirectory(input);
        var config = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var destination = Destination(source, output ?? manifest.Name + ".app", ".app");
        var extraResources = (manifest.Resources ?? [])
            .Select(item => Path.TrimEndingDirectorySeparator(Path.GetFullPath(item, config))).ToArray();
        foreach (var resource in extraResources)
            if (Directory.Exists(resource)) RequireOutside(BundleFiles.ResolveDirectory(resource), destination);
        var mappedResources = ReadResourceFiles(manifest.ResourceFiles, config, destination, extraResources, manifest.Icon is not null);

        var app = MacMachO.Read(RegularFile(Path.Combine(source, manifest.Executable)));
        var minVersion = app.Values.Max()!;
        foreach (var library in Directory.EnumerateFiles(source, "*.dylib"))
        {
            var slices = MacMachO.Read(RegularFile(library), library: true);
            foreach (var cpu in app.Keys)
            {
                if (!slices.TryGetValue(cpu, out var minimum))
                    throw new InvalidDataException($"'{library}' does not cover every application architecture.");
                if (minimum > minVersion) minVersion = minimum;
            }
        }
        if (manifest.MinimumSystemVersion is { } declared)
        {
            var version = Version.Parse(declared);
            var normalized = new Version(version.Major, version.Minor, Math.Max(version.Build, 0));
            if (normalized < minVersion)
                throw new ArgumentException($"minimumSystemVersion must be at least {minVersion} for this publish.");
            minVersion = normalized;
        }

        var plist = CreatePlist(manifest, config, minVersion);
        var staging = CreateStage(destination);
        try
        {
            var contents = Path.Combine(staging, "Contents");
            var macOs = Path.Combine(contents, "MacOS");
            CopyDirectory(source, macOs, token);
            var executable = Path.Combine(macOs, manifest.Executable);
            File.SetUnixFileMode(executable, File.GetUnixFileMode(executable) | Executable);
            var resources = Directory.CreateDirectory(Path.Combine(contents, "Resources")).FullName;
            if (manifest.Icon is { } icon)
                File.Copy(RegularFile(Path.GetFullPath(icon, config)), Path.Combine(resources, "AppIcon.icns"));
            foreach (var path in extraResources)
            {
                token.ThrowIfCancellationRequested();
                var target = Path.Combine(resources, Path.GetFileName(path));
                if (Path.Exists(target)) throw new IOException($"Duplicate bundle resource '{target}'.");
                if (Directory.Exists(path)) CopyDirectory(BundleFiles.ResolveDirectory(path), target, token);
                else File.Copy(RegularFile(path), target);
            }
            foreach (var (sourcePath, relativeTarget, directory) in mappedResources)
            {
                token.ThrowIfCancellationRequested();
                var target = Path.Combine(resources, relativeTarget);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (directory) CopyDirectory(sourcePath, target, token, mapped: true);
                else MacBundleMappedFile.Copy(sourcePath, target);
            }
            plist.Save(Path.Combine(contents, "Info.plist"));
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            Console.WriteLine(destination);
            return 0;
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
    }

    internal async Task<int> DiskImageAsync(string input, string? output, string? volumeName, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Disk image creation requires macOS and hdiutil.");
        var source = BundleFiles.ResolveDirectory(input);
        if (!source.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(source, "Contents", "Info.plist")))
            throw new ArgumentException("Supply a completed macOS .app bundle.");
        var name = Path.GetFileNameWithoutExtension(source);
        ValidateName(volumeName ?? name, "volume name");
        var destination = Destination(source, output ?? name + ".dmg", ".dmg");
        var staging = CreateStage(destination);
        try
        {
            var volume = Directory.CreateDirectory(Path.Combine(staging, "volume")).FullName;
            var copy = await processes.RunAsync(new("/usr/bin/ditto", [source, Path.Combine(volume, Path.GetFileName(source))]), token);
            if (copy != 0) return copy;
            Directory.CreateSymbolicLink(Path.Combine(volume, "Applications"), "/Applications");
            var pending = Path.Combine(staging, "disk.dmg");
            var status = await processes.RunAsync(new("/usr/bin/hdiutil",
                ["create", "-srcfolder", volume, "-volname", volumeName ?? name, "-format", "UDZO", pending]), token);
            if (status != 0) return status;
            token.ThrowIfCancellationRequested();
            File.Move(pending, destination);
            Console.WriteLine(destination);
            return 0;
        }
        finally { Directory.Delete(staging, recursive: true); }
    }

    private static XDocument CreatePlist(Manifest manifest, string config, Version minimum)
    {
        var properties = new XElement("dict");
        void Set(string key, object value) => properties.Add(new XElement("key", key), value is XElement element ? element : new XElement("string", value));
        Set("CFBundleInfoDictionaryVersion", "6.0");
        Set("CFBundlePackageType", "APPL");
        Set("CFBundleIdentifier", manifest.Identifier);
        Set("CFBundleExecutable", manifest.Executable);
        Set("CFBundleName", manifest.Name);
        Set("CFBundleDisplayName", manifest.Name);
        Set("CFBundleShortVersionString", manifest.Version);
        Set("CFBundleVersion", manifest.BuildVersion ?? manifest.Version);
        Set("LSMinimumSystemVersion", minimum.ToString(minimum.Build == 0 ? 2 : 3));
        if (manifest.Icon is not null) Set("CFBundleIconFile", "AppIcon.icns");
        if (manifest.Schemes is { Length: > 0 } schemes)
            Set("CFBundleURLTypes", new XElement("array", new XElement("dict",
                new XElement("key", "CFBundleURLName"), new XElement("string", manifest.Identifier),
                new XElement("key", "CFBundleTypeRole"), new XElement("string", "Viewer"),
                new XElement("key", "CFBundleURLSchemes"), new XElement("array",
                    schemes.Select(scheme => scheme.ToLowerInvariant()).Distinct().Select(scheme => new XElement("string", scheme))))));
        if (manifest.FileAssociations is { Length: > 0 } fileTypes)
        {
            Set("CFBundleDocumentTypes", new XElement("array", fileTypes.Select(item => new XElement("dict",
                new XElement("key", "CFBundleTypeName"), new XElement("string", item.Name),
                new XElement("key", "CFBundleTypeRole"), new XElement("string", item.Role),
                new XElement("key", "LSHandlerRank"), new XElement("string", "Owner"),
                new XElement("key", "LSItemContentTypes"), new XElement("array", new XElement("string", item.GetTypeIdentifier(manifest.Identifier)))))));
            Set("UTExportedTypeDeclarations", new XElement("array", fileTypes.Select(item => new XElement("dict",
                new XElement("key", "UTTypeIdentifier"), new XElement("string", item.GetTypeIdentifier(manifest.Identifier)),
                new XElement("key", "UTTypeDescription"), new XElement("string", item.Name),
                new XElement("key", "UTTypeConformsTo"), new XElement("array", new XElement("string", "public.data"),
                    new XElement("string", "public.content")),
                new XElement("key", "UTTypeTagSpecification"), new XElement("dict",
                    new XElement("key", "public.filename-extension"), new XElement("array",
                        item.Extensions.Select(extension => new XElement("string", extension.ToLowerInvariant()))),
                    new XElement("key", "public.mime-type"), new XElement("string", item.MimeType))))));
        }
        if (manifest.InfoPlist is { } extra) AddProperties(properties, Path.GetFullPath(extra, config));
        return new(new XDeclaration("1.0", "UTF-8", null),
            // Required Apple plist DOCTYPE identifier; emitting XML does not retrieve the DTD.
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null), // sonda-ignore: cs/cleartext-url
            new XElement("plist", new XAttribute("version", "1.0"), properties));
    }

    private static void AddProperties(XElement properties, string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var root = XDocument.Load(reader).Root;
        if (root?.Name != "plist" || root.Elements().ToArray() is not [var dict] || dict.Name != "dict")
            throw new InvalidDataException("Expected an XML property list with a dictionary root.");
        var names = properties.Elements("key").Select(key => key.Value).ToHashSet(StringComparer.Ordinal);
        var entries = dict.Elements().ToArray();
        for (var index = 0; index < entries.Length; index += 2)
        {
            var key = entries[index];
            if (key.Name != "key" || key.HasElements || index + 1 == entries.Length || entries[index + 1].Name == "key")
                throw new InvalidDataException("Invalid key-value pair in the additional property list.");
            if (!names.Add(key.Value)) throw new InvalidDataException($"Property '{key.Value}' already has a value.");
            ValidateProperty(entries[index + 1]);
            properties.Add(key, entries[index + 1]);
        }
    }

    private static void ValidateProperty(XElement value)
    {
        if (value.Name.Namespace != XNamespace.None || value.Name.LocalName is not
            ("array" or "dict" or "key" or "string" or "integer" or "real" or "true" or "false" or "date" or "data"))
            throw new InvalidDataException($"Invalid property list element '{value.Name}'.");
        foreach (var child in value.Elements()) ValidateProperty(child);
    }

    private static void Validate(Manifest manifest)
    {
        ValidateName(manifest.Name, "app name");
        if (!Regex.IsMatch(manifest.Identifier, @"\A[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use a reverse-DNS bundle identifier such as org.example.app.");
        FileAssociation.ValidateAll(manifest.FileAssociations);
        if (manifest.FileAssociations is { } fileTypes &&
            fileTypes.Select(item => item.GetTypeIdentifier(manifest.Identifier)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != fileTypes.Length)
            throw new ArgumentException("Use a unique macOS type identifier for each file association.");
        if (!Regex.IsMatch(manifest.Executable, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use the published apphost filename for executable.");
        if (!Regex.IsMatch(manifest.Version, @"\A[0-9]+\.[0-9]+\.[0-9]+\z", RegexOptions.NonBacktracking) ||
            manifest.BuildVersion is { } build && !Regex.IsMatch(build, @"\A[0-9]+(?:\.[0-9]+){0,2}\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Use a three-part numeric version and an optional numeric buildVersion of up to three parts.");
        if (manifest.MinimumSystemVersion is { } minimum &&
            (!Version.TryParse(minimum, out var version) || version.Revision >= 0))
            throw new ArgumentException("Use a macOS minimumSystemVersion such as 15.0.");
        if (manifest.Icon is { } icon && !Path.GetExtension(icon).Equals(".icns", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use an ICNS icon.");
        if (manifest.Schemes?.Any(scheme => scheme is null || !Uri.CheckSchemeName(scheme)) == true)
            throw new ArgumentException("Use valid URI scheme names in schemes.");
        if (manifest.Resources?.Any(string.IsNullOrWhiteSpace) == true)
            throw new ArgumentException("Use nonempty paths in resources.");
    }

    private static void ValidateName(string name, string kind)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name is "." or ".." ||
            name.AsSpan().ContainsAny('/', '\\', ':') || name.Any(char.IsControl))
            throw new ArgumentException($"Use a nonempty filename without path separators for {kind}.");
    }

    private static List<(string Source, string Target, bool Directory)> ReadResourceFiles(JsonElement? files,
        string config, string destination, string[] legacyResources, bool hasIcon)
    {
        if (files is null) return [];
        if (files.Value.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Use an object mapping relative resource destinations to sources in resourceFiles.");

        var claims = legacyResources.Select(path => Path.GetFileName(path).Normalize()).ToList();
        if (hasIcon) claims.Add("AppIcon.icns");
        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(string, string, bool)>();
        foreach (var file in files.Value.EnumerateObject())
        {
            var segments = file.Name.Split('/');
            foreach (var segment in segments) ValidateName(segment, "a resourceFiles destination component");
            if (file.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(file.Value.GetString()))
                throw new ArgumentException($"Set a source path for resourceFiles destination '{file.Name}'.");

            // Detect case and normalization conflicts on Linux too, before staging for a Mac volume.
            var key = file.Name.Normalize();
            if (claims.Any(other => Includes(key, other) || Includes(other, key)))
                throw new ArgumentException($"Conflicting bundle resource destination '{file.Name}'.");
            claims.Add(key);
            int slash = file.Name.IndexOf('/');
            while (slash >= 0)
            {
                string parent = file.Name[..slash];
                string normalized = parent.Normalize();
                if (!parents.TryAdd(normalized, parent) && parents[normalized] != parent)
                    throw new ArgumentException($"Conflicting bundle resource directory spelling '{parent}'.");
                slash = file.Name.IndexOf('/', slash + 1);
            }

            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(file.Value.GetString()!, config));
            if (Directory.Exists(source))
            {
                if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Refusing bundle input link '{source}'.");
                source = BundleFiles.ResolveDirectory(source);
                RequireOutside(source, destination);
                entries.Add((source, file.Name, true));
            }
            else entries.Add((MacBundleMappedFile.RequireRegular(source), file.Name, false));
        }
        return entries;

        static bool Includes(string root, string path) =>
            string.Equals(root, path, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string Destination(string source, string requested, string extension)
    {
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        var output = Path.GetFullPath(requested);
        var target = Path.Combine(BundleFiles.ResolveDirectory(Path.GetDirectoryName(output)!), Path.GetFileName(output));
        RequireOutside(source, target);
        return BundleFiles.ResolveDestination(source, target, extension);
    }

    private static void RequireOutside(string source, string destination)
    {
        var comparison = OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = Path.EndsInDirectorySeparator(source) ? source : source + Path.DirectorySeparatorChar;
        if (destination.StartsWith(prefix, comparison) ||
            destination.Equals(source, comparison))
            throw new ArgumentException("Write the package outside the input directory.");
    }

    private static string CreateStage(string destination) => Directory.CreateDirectory(
        Path.Combine(Path.GetDirectoryName(destination)!, $".sharpite-{Guid.NewGuid():N}")).FullName;

    private static string RegularFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException($"Expected a regular file at '{path}'.");
        return path;
    }

    [SupportedOSPlatform("macos"), SupportedOSPlatform("linux")]
    private static void CopyDirectory(string source, string destination, CancellationToken token, bool mapped = false)
    {
        Directory.CreateDirectory(destination);
        var names = mapped ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (names?.Add(entry.Name.Normalize()) == false)
                throw new IOException($"Conflicting bundle resource entry '{entry.FullName}'.");
            var target = Path.Combine(destination, entry.Name);
            if (entry.LinkTarget is { } link)
            {
                if (mapped || Path.IsPathRooted(link) || link.Split('/').Contains("..", StringComparer.Ordinal))
                    throw new InvalidDataException($"Refusing bundle input link '{entry.FullName}'.");
                File.CreateSymbolicLink(target, link);
            }
            else if (entry.Attributes.HasFlag(FileAttributes.Directory)) CopyDirectory(entry.FullName, target, token, mapped);
            else if (mapped) MacBundleMappedFile.Copy(entry.FullName, target);
            else
            {
                File.Copy(entry.FullName, target);
                // Preserve normal permissions, while stripping special mode bits from the staged copy.
                File.SetUnixFileMode(target, File.GetUnixFileMode(entry.FullName) & ~SpecialModes);
            }
        }
    }
}
