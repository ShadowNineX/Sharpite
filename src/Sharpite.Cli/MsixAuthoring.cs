using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Xml.Linq;

namespace Sharpite.Cli;

internal sealed record MsixAuthoring(string IdentityName, string Publisher, string Version, string DisplayName,
    string PublisherDisplayName, string Executable, string Icon, string? Description = null)
{
    private static readonly XNamespace Foundation = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
    private static readonly XNamespace Uap = "http://schemas.microsoft.com/appx/manifest/uap/windows10";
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
        return metadata;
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
        foreach (var logo in Logos)
            if (occupied.Contains(logo.Name))
                throw new InvalidDataException($"MSIX metadata cannot replace existing artwork '{logo.Name}'.");

        if (string.IsNullOrWhiteSpace(Icon)) throw new InvalidDataException("Set MSIX icon to a regular PNG or SVG file.");
        var icon = Path.GetFullPath(Icon, Path.GetDirectoryName(metadataPath)!);
        if (!WindowsInstallerFiles.IsWindowsLeaf(Path.GetFileName(icon)) || Path.GetExtension(icon).ToLowerInvariant() is not (".png" or ".svg") ||
            (File.GetAttributes(icon) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("Set MSIX icon to a regular PNG or SVG file.");
        var artwork = IconGenerator.ReadArtwork(icon);
        Directory.CreateDirectory(assets);
        foreach (var (name, width, height) in Logos)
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
        return new XDocument(
            new XElement(Foundation + "Package",
                new XAttribute(XNamespace.Xmlns + "uap", Uap),
                new XAttribute(XNamespace.Xmlns + "rescap", Restricted),
                new XAttribute("IgnorableNamespaces", "uap rescap"),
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
                            new XElement(Uap + "SplashScreen", new XAttribute("Image", Artwork("SplashScreen.png")))))),
                new XElement(Foundation + "Capabilities",
                    new XElement(Restricted + "Capability", new XAttribute("Name", "runFullTrust")))));
    }
}
