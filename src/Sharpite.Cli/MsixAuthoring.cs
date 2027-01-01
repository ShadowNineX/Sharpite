using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Sharpite.Cli;

internal sealed record MsixAuthoring(string IdentityName, string Publisher, string Version, string DisplayName,
    string PublisherDisplayName, string Executable, string Icon, string? Description = null,
    MsixProtocol[]? Protocols = null, MsixFileAssociation[]? FileAssociations = null)
{
    private static readonly XNamespace Foundation = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
    private static readonly XNamespace Uap = "http://schemas.microsoft.com/appx/manifest/uap/windows10";
    private static readonly XNamespace Uap3 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/3";
    private static readonly XNamespace Uap10 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/10";
    private static readonly XNamespace Restricted = "http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities";
    private static readonly (string Name, int Width, int Height)[] Logos =
    [
        ("StoreLogo.png", 50, 50),
        ("Square44x44Logo.png", 44, 44),
        ("Square150x150Logo.png", 150, 150),
        ("Wide310x150Logo.png", 310, 150),
        ("SplashScreen.png", 620, 300)
    ];

    internal static MsixAuthoring Read(string path)
    {
        using var input = File.OpenRead(path);
        var metadata = JsonSerializer.Deserialize<MsixAuthoring>(input, BundleFiles.ManifestJson) ??
            throw new InvalidDataException("Expected an MSIX metadata object.");
        if (string.IsNullOrWhiteSpace(metadata.DisplayName) || string.IsNullOrWhiteSpace(metadata.PublisherDisplayName) ||
            metadata.Description is { } description && string.IsNullOrWhiteSpace(description))
            throw new InvalidDataException("Set nonempty MSIX displayName, publisherDisplayName and description when supplied.");
        if (string.IsNullOrWhiteSpace(metadata.Publisher))
            throw new InvalidDataException("Set the MSIX publisher to a distinguished name such as 'CN=Example'.");
        try { _ = new X500DistinguishedName(metadata.Publisher); }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            throw new InvalidDataException("Set the MSIX publisher to a distinguished name such as 'CN=Example'.", ex);
        }
        metadata.ValidateAssociations();
        return metadata;
    }

    private void ValidateAssociations()
    {
        var schemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var protocol in Protocols ?? [])
        {
            if (protocol?.Scheme is not { Length: >= 2 and <= 2048 } scheme ||
                !Uri.CheckSchemeName(scheme) || !schemes.Add(scheme))
                throw new InvalidDataException("Use unique MSIX protocol schemes of 2 to 2048 characters without a trailing colon.");
            ValidateAssociationDisplayName(protocol.DisplayName);
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var registeredExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var association in FileAssociations ?? [])
        {
            if (association is null || !Regex.IsMatch(association.Name,
                    @"\A[a-z0-9][a-z0-9._-]{0,63}\z", RegexOptions.NonBacktracking) || !names.Add(association.Name))
                throw new InvalidDataException("Use unique lowercase MSIX file association names of 1 to 64 characters without spaces.");
            if (association.Extensions.Length is < 1 or > 1000 || association.Extensions.Any(extension =>
                    extension is null || !AssociationExtension.IsValid(extension) || !registeredExtensions.Add(extension)))
                throw new InvalidDataException("Use 1 to 1000 unique MSIX file extensions per association without a leading dot or wildcard.");
            ValidateAssociationDisplayName(association.DisplayName);
        }
    }

    private static void ValidateAssociationDisplayName(string? name)
    {
        if (name is not null && (name.Length is < 1 or > 256 || char.IsWhiteSpace(name[0]) ||
                char.IsWhiteSpace(name[^1]) || name.Any(char.IsControl)))
            throw new InvalidDataException("Use an MSIX association displayName of 1 to 256 display characters without surrounding whitespace.");
    }

    internal string Stage(string staging, string metadataPath, string executable, string architecture, CancellationToken token)
    {
        var entries = Directory.EnumerateFileSystemEntries(staging)
            .ToDictionary(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        if (entries.ContainsKey("AppxManifest.xml"))
            throw new InvalidDataException("MSIX metadata cannot replace an existing AppxManifest.xml.");
        var assets = entries.GetValueOrDefault("Assets") ?? Path.Combine(staging, "Assets");
        if (entries.ContainsKey("Assets") && !Directory.Exists(assets))
            throw new InvalidDataException("MSIX metadata requires Assets to be a directory.");
        var occupied = Directory.Exists(assets)
            ? Directory.EnumerateFileSystemEntries(assets).Select(path => Path.GetFileName(path)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var logos = FileAssociations is { Length: > 0 } ? [.. Logos, ("FileIcon.png", 44, 44)] : Logos;
        foreach (var logo in logos)
            if (occupied.Contains(logo.Name))
                throw new InvalidDataException($"MSIX metadata cannot replace existing artwork '{logo.Name}'.");

        if (string.IsNullOrWhiteSpace(Icon)) throw new InvalidDataException("Set MSIX icon to a regular PNG or SVG file.");
        var icon = Path.GetFullPath(Icon, Path.GetDirectoryName(metadataPath)!);
        if (!WindowsInstallerFiles.IsWindowsLeaf(Path.GetFileName(icon)) || Path.GetExtension(icon).ToLowerInvariant() is not (".png" or ".svg") ||
            (File.GetAttributes(icon) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("Set MSIX icon to a regular PNG or SVG file.");
        var artwork = IconGenerator.ReadArtwork(icon);
        Directory.CreateDirectory(assets);
        foreach (var (name, width, height) in logos)
        {
            token.ThrowIfCancellationRequested();
            using var output = new FileStream(Path.Combine(assets, name), FileMode.CreateNew, FileAccess.Write);
            output.Write(IconGenerator.RenderContainedPng(artwork, width, height));
        }

        var manifest = Path.Combine(staging, "AppxManifest.xml");
        using var destination = new FileStream(manifest, FileMode.CreateNew, FileAccess.Write);
        CreateManifest(executable, architecture, Path.GetFileName(assets)).Save(destination);
        return manifest;
    }

    private XDocument CreateManifest(string executable, string architecture, string assets)
    {
        string Artwork(string filename) => $@"{assets}\{filename}";
        var description = Description ?? DisplayName;
        var hasFiles = FileAssociations is { Length: > 0 };
        var hasProtocols = Protocols is { Length: > 0 };
        return new XDocument(
            new XElement(Foundation + "Package",
                new XAttribute(XNamespace.Xmlns + "uap", Uap),
                new XAttribute(XNamespace.Xmlns + "rescap", Restricted),
                hasFiles ? new XAttribute(XNamespace.Xmlns + "uap3", Uap3) : null,
                hasProtocols ? new XAttribute(XNamespace.Xmlns + "uap10", Uap10) : null,
                new XAttribute("IgnorableNamespaces", "uap rescap" + (hasFiles ? " uap3" : "") +
                    (hasProtocols ? " uap10" : "")),
                new XElement(Foundation + "Identity",
                    new XAttribute("Name", IdentityName), new XAttribute("Publisher", Publisher),
                    new XAttribute("Version", Version), new XAttribute("ProcessorArchitecture", architecture)),
                new XElement(Foundation + "Properties",
                    new XElement(Foundation + "DisplayName", DisplayName),
                    new XElement(Foundation + "PublisherDisplayName", PublisherDisplayName),
                    new XElement(Foundation + "Description", description),
                    new XElement(Foundation + "Logo", Artwork("StoreLogo.png"))),
                new XElement(Foundation + "Dependencies",
                    new XElement(Foundation + "TargetDeviceFamily", new XAttribute("Name", "Windows.Desktop"),
                        new XAttribute("MinVersion", "10.0.19041.0"), new XAttribute("MaxVersionTested", "10.0.26100.0"))),
                new XElement(Foundation + "Resources",
                    new XElement(Foundation + "Resource", new XAttribute("Language", "en-us"))),
                new XElement(Foundation + "Applications",
                    new XElement(Foundation + "Application", new XAttribute("Id", "App"),
                        new XAttribute("Executable", executable), new XAttribute("EntryPoint", "Windows.FullTrustApplication"),
                        new XElement(Uap + "VisualElements",
                            new XAttribute("DisplayName", DisplayName), new XAttribute("Description", description),
                            new XAttribute("BackgroundColor", "transparent"),
                            new XAttribute("Square150x150Logo", Artwork("Square150x150Logo.png")),
                            new XAttribute("Square44x44Logo", Artwork("Square44x44Logo.png")),
                            new XElement(Uap + "DefaultTile", new XAttribute("Wide310x150Logo", Artwork("Wide310x150Logo.png"))),
                            new XElement(Uap + "SplashScreen", new XAttribute("Image", Artwork("SplashScreen.png")))),
                        CreateExtensions(Artwork("FileIcon.png")))),
                new XElement(Foundation + "Capabilities",
                    new XElement(Restricted + "Capability", new XAttribute("Name", "runFullTrust")))));
    }

    private XElement? CreateExtensions(string fileIcon)
    {
        if ((Protocols is null or []) && (FileAssociations is null or [])) return null;
        var extensions = new XElement(Foundation + "Extensions");
        foreach (var protocol in Protocols ?? [])
            extensions.Add(new XElement(Uap10 + "Extension", new XAttribute("Category", "windows.protocol"),
                new XElement(Uap10 + "Protocol", new XAttribute("Name", protocol.Scheme.ToLowerInvariant()),
                    new XAttribute("Parameters", "\"%1\""),
                    new XElement(Uap10 + "DisplayName", protocol.DisplayName ?? DisplayName))));
        foreach (var association in FileAssociations ?? [])
            extensions.Add(new XElement(Uap3 + "Extension", new XAttribute("Category", "windows.fileTypeAssociation"),
                new XElement(Uap3 + "FileTypeAssociation", new XAttribute("Name", association.Name),
                    new XAttribute("Parameters", "\"%1\""),
                    new XElement(Uap + "DisplayName", association.DisplayName ?? DisplayName),
                    new XElement(Uap + "Logo", fileIcon),
                    new XElement(Uap + "SupportedFileTypes", association.Extensions.Select(extension =>
                        new XElement(Uap + "FileType", "." + extension.ToLowerInvariant()))))));
        return extensions;
    }
}

internal sealed record MsixProtocol(string Scheme, string? DisplayName = null);
internal sealed record MsixFileAssociation(string Name, string[] Extensions, string? DisplayName = null);
