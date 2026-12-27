using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

/// <summary>Discovers a Sharpite-signed manifest through the Wails update-manifest protocol.</summary>
/// <remarks>
/// Wails fields are discovery hints only. A Wails document must carry a
/// <c>metadata.sharpite.manifest</c> HTTPS URL; the referenced Sharpite envelope
/// authenticates the application, target, version, artifact URL, size and digest.
/// </remarks>
public sealed class WailsUpdateSource : UpdateSource
{
    private const int MaximumManifestBytes = 512 * 1024;
    private readonly Uri endpoint;
    private readonly string? channel;

    /// <summary>Configures a Wails manifest endpoint.</summary>
    /// <param name="endpoint">An HTTPS URL, optionally containing Wails placeholders.</param>
    /// <param name="channel">An optional channel sent to the endpoint.</param>
    public WailsUpdateSource(Uri endpoint, string? channel = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!UpdateManifest.IsHttps(endpoint))
            throw new ArgumentException("The Wails endpoint must be an HTTPS URL.", nameof(endpoint));
        if (channel is { Length: > 64 } || channel?.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.') == true)
            throw new ArgumentException("The Wails channel contains unsupported characters.", nameof(channel));
        this.endpoint = endpoint;
        this.channel = string.IsNullOrEmpty(channel) ? null : channel;
    }

    internal override async ValueTask<UpdateManifestLocation?> LocateAsync(UpdateCheck check, UpdateHttp http, CancellationToken token)
    {
        var (platform, arch) = PlatformFor(check.Target);
        var requestUri = ExpandEndpoint(platform, arch, check.CurrentVersion, channel);
        using var response = await http.GetAsync(requestUri, token, ConfigureRequest,
            HttpStatusCode.NoContent, HttpStatusCode.NotFound).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;

        var document = await UpdateHttp.ReadJsonAsync(response, WailsUpdateJson.Default.WailsManifest,
            MaximumManifestBytes, "Wails update manifest", token).ConfigureAwait(false);
        var releaseVersion = document.Version?.StartsWith('v') == true ? document.Version[1..] : document.Version;
        if (document.SchemaVersion is > 1 || UpdateVersion.TryParse(releaseVersion) is null)
            throw new InvalidDataException("The Wails update manifest has an unsupported version.");
        if (document.Channel is { } publishedChannel && channel is { } expectedChannel && publishedChannel != expectedChannel)
            return null;

        var artifact = document.Artifacts?.FirstOrDefault(candidate =>
            candidate is not null && Matches(candidate.Platform, platform) && Matches(candidate.Arch, arch));
        var manifestBase = response.RequestMessage?.RequestUri ?? requestUri;
        if (artifact is null || string.IsNullOrWhiteSpace(artifact.Url) ||
            !Uri.TryCreate(manifestBase, artifact.Url, out var artifactUri) || artifactUri is null ||
            !UpdateManifest.IsHttps(artifactUri))
            return null;
        if (!TryGetSharpiteManifest(document.Metadata, check.Target, artifactUri, out var sidecar))
            return null;

        return new(sidecar, Configure: null, ReleaseVersion: releaseVersion,
            ArtifactUri: artifactUri, ArtifactSize: artifact.Size > 0 ? artifact.Size : null);
    }

    private static ValueTask ConfigureRequest(HttpRequestMessage request, CancellationToken token)
    {
        request.Headers.Accept.ParseAdd("application/json");
        return ValueTask.CompletedTask;
    }

    private static bool TryGetSharpiteManifest(JsonElement? metadata, string target, Uri artifact, out Uri manifest)
    {
        manifest = null!;
        if (metadata is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty("sharpite", out var sharpite) || sharpite.ValueKind != JsonValueKind.Object ||
            !sharpite.TryGetProperty("manifest", out var sidecar) || sidecar.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(sidecar.GetString(), UriKind.Absolute, out var sidecarUri) || sidecarUri is null || !UpdateManifest.IsHttps(sidecarUri) ||
            !sharpite.TryGetProperty("artifact", out var declaredArtifact) || declaredArtifact.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(declaredArtifact.GetString(), UriKind.Absolute, out var declaredArtifactUri) || declaredArtifactUri is null ||
            !UpdateManifest.IsHttps(declaredArtifactUri) || declaredArtifactUri != artifact)
            return false;
        manifest = sidecarUri;
        if (sharpite.TryGetProperty("target", out var declaredTarget) &&
            (declaredTarget.ValueKind != JsonValueKind.String || declaredTarget.GetString() != target)) return false;
        return true;
    }

    private static bool Matches(string? value, string expected) => string.IsNullOrWhiteSpace(value) ||
        value.Equals(expected, StringComparison.OrdinalIgnoreCase) || expected switch
        {
            "darwin" when value.Equals("macos", StringComparison.OrdinalIgnoreCase) => true,
            "windows" when value.Equals("win", StringComparison.OrdinalIgnoreCase) => true,
            "amd64" when value.Equals("x86_64", StringComparison.OrdinalIgnoreCase) => true,
            "386" when value.Equals("x86", StringComparison.OrdinalIgnoreCase) => true,
            "arm64" when value.Equals("aarch64", StringComparison.OrdinalIgnoreCase) => true,
            _ => false
        };

    private static (string Platform, string Arch) PlatformFor(string target)
    {
        var parts = target.Split('-');
        if (parts.Length < 2 || parts[0] is not ("linux" or "win" or "osx") ||
            parts[1] is not ("x86" or "x64" or "arm64"))
            throw new InvalidDataException($"The target '{target}' cannot be mapped to a Wails platform.");
        return (parts[0] switch { "linux" => "linux", "win" => "windows", _ => "darwin" },
            parts[1] switch { "x86" => "386", "x64" => "amd64", _ => "arm64" });
    }

    private Uri ExpandEndpoint(string platform, string arch, string version, string? releaseChannel)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["platform"] = platform, ["arch"] = arch, ["version"] = version
        };
        if (releaseChannel is not null) values["channel"] = releaseChannel;
        var text = endpoint.OriginalString;
        var consumed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            var placeholder = "{{" + key + "}}";
            if (text.Contains(placeholder, StringComparison.Ordinal)) consumed.Add(key);
            text = text.Replace(placeholder, Uri.EscapeDataString(value), StringComparison.Ordinal);
        }
        var query = new List<string>();
        foreach (var (key, value) in values)
            if (!consumed.Contains(key)) query.Add(Uri.EscapeDataString(key) + "=" + Uri.EscapeDataString(value));
        return query.Count == 0 ? new Uri(text) :
            new Uri(text + (text.Contains('?', StringComparison.Ordinal) ? "&" : "?") + string.Join('&', query));
    }
}

internal sealed record WailsManifest(int? SchemaVersion, string? Version, string? Channel,
    WailsArtifact[]? Artifacts, JsonElement? Metadata);

internal sealed record WailsArtifact(string? Url, string? Platform, string? Arch, long Size);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(WailsManifest))]
internal sealed partial class WailsUpdateJson : JsonSerializerContext;
