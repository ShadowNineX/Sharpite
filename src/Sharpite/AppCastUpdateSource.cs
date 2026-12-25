using System.Xml;
using System.Xml.Linq;

namespace Sharpite;

/// <summary>Discovers signed Sharpite manifests linked from a Sparkle AppCast.</summary>
public sealed class AppCastUpdateSource : UpdateSource
{
    // Namespace identifier only. All network requests use HTTPS.
    private static readonly XNamespace Sparkle = "http://www.andymatuschak.org/xml-namespaces/sparkle"; // sonda-ignore: cs/cleartext-url
    private static readonly XNamespace Sharpite = "https://sharpite.dev/xml-namespaces/update";
    private readonly Uri feed;

    /// <summary>Allows semantic prereleases from the feed. Defaults to stable releases only.</summary>
    public bool IncludePrereleases { get; init; }

    /// <summary>Configures an HTTPS AppCast feed.</summary>
    /// <param name="feed">The HTTPS address of the AppCast.</param>
    public AppCastUpdateSource(Uri feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (!UpdateManifest.IsHttps(feed)) throw new ArgumentException("An HTTPS AppCast is required.", nameof(feed));
        this.feed = feed;
    }

    internal override async ValueTask<UpdateManifestLocation?> LocateAsync(UpdateCheck check, UpdateHttp http, CancellationToken token)
    {
        using var response = await http.GetAsync(feed, token).ConfigureAwait(false);
        var bytes = await UpdateHttp.ReadLimitedAsync(response, 1024 * 1024, "AppCast", token).ConfigureAwait(false);
        XDocument document;
        try
        {
            using var stream = new MemoryStream(bytes.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader);
        }
        catch (XmlException ex) { throw new InvalidDataException("Invalid AppCast XML.", ex); }
        var channel = document.Element("rss")?.Element("channel");
        if (channel is null) throw new InvalidDataException("Invalid AppCast channel.");
        var best = UpdateVersion.Parse(check.CurrentVersion);
        XElement? selected = null;
        string? selectedVersion = null;
        var expectedOs = check.Target.StartsWith("win-", StringComparison.Ordinal) ? "windows" :
            check.Target.StartsWith("osx-", StringComparison.Ordinal) ? "macos" :
            check.Target.StartsWith("linux-", StringComparison.Ordinal) ? "linux" : null;
        foreach (var enclosure in channel.Elements("item").Elements("enclosure"))
        {
            if ((string?)enclosure.Attribute(Sharpite + "target") != check.Target) continue;
            var item = enclosure.Parent!;
            var os = (string?)enclosure.Attribute(Sparkle + "os") ?? (string?)item.Element(Sparkle + "os");
            if (os is not null && os != expectedOs) continue;
            var version = (string?)enclosure.Attribute(Sparkle + "shortVersionString") ??
                (string?)item.Element(Sparkle + "shortVersionString") ??
                (string?)enclosure.Attribute(Sparkle + "version") ?? (string?)item.Element(Sparkle + "version");
            if (UpdateVersion.TryParse(version) is not { } parsed || parsed.IsPrerelease && !IncludePrereleases ||
                parsed.CompareTo(best) <= 0) continue;
            selected = enclosure;
            selectedVersion = version;
            best = parsed;
        }
        if (selected is null) return null;
        if (!Uri.TryCreate((string?)selected.Attribute("url"), UriKind.Absolute, out var artifact) || !UpdateManifest.IsHttps(artifact) ||
            !Uri.TryCreate((string?)selected.Attribute(Sharpite + "manifest"), UriKind.Absolute, out var manifest) || !UpdateManifest.IsHttps(manifest))
            throw new InvalidDataException("The AppCast release needs HTTPS artifact and signed manifest URLs.");
        return new(manifest, ReleaseVersion: selectedVersion, ArtifactUri: artifact);
    }
}
