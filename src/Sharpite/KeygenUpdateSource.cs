using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

/// <summary>Options for license-aware release discovery through the Keygen distribution API.</summary>
public sealed record KeygenUpdateOptions
{
    /// <summary>The HTTPS Keygen API base. Include the API version path for a self-hosted instance.</summary>
    public Uri? ApiBase { get; init; }

    /// <summary>The Keygen product UUID to use when release versions overlap across products.</summary>
    public Guid? Product { get; init; }

    /// <summary>The Keygen package UUID or key to scope release discovery to.</summary>
    public string? Package { get; init; }

    /// <summary>The release channel, which can be stable, rc, beta, alpha, or dev.</summary>
    public string Channel { get; init; } = "stable";

    /// <summary>Optional Keygen version constraint, such as <c>1.0</c> for upgrades within the current major version.</summary>
    public string? Constraint { get; init; }

    /// <summary>Returns a runtime Keygen access token or null to use a license key or open distribution.</summary>
    public Func<CancellationToken, ValueTask<string?>>? AccessToken { get; init; }

    /// <summary>Returns the current user's license key when there is no access token.</summary>
    public Func<CancellationToken, ValueTask<string?>>? LicenseKey { get; init; }

    /// <summary>Returns the manifest filename for the current package. Defaults to <c>latest-{target}.json</c>.</summary>
    public Func<UpdateCheck, string>? ManifestAssetName { get; init; }
}

/// <summary>Discovers publisher-signed manifests from Keygen releases accessible to the installed application.</summary>
public sealed class KeygenUpdateSource : UpdateSource
{
    private const int MaximumReleaseBytes = 1024 * 1024;
    private const int DevelopmentChannel = 4;
    private const string JsonApi = "application/vnd.api+json";
    private readonly KeygenUpdateOptions options;
    private readonly Uri account;
    private readonly string upgradeQuery;
    private readonly int channelRank;

    /// <summary>Configures a Keygen distribution account.</summary>
    /// <param name="account">The Keygen account UUID or slug.</param>
    /// <param name="options">Optional release channel, product, package and authentication settings.</param>
    public KeygenUpdateSource(string account, KeygenUpdateOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        if (!account.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Supply a Keygen account UUID or slug.", nameof(account));
        this.options = options ?? new();
        var api = this.options.ApiBase ?? new Uri("https://api.keygen.sh/v1/");
        if (!UpdateManifest.IsHttps(api) || api.Query.Length != 0)
            throw new ArgumentException("The Keygen API base must be an HTTPS URL without a query.", nameof(options));
        this.account = new(new Uri(api.AbsoluteUri.TrimEnd('/') + "/"), $"accounts/{account}/");
        channelRank = ChannelRank(this.options.Channel);
        if (channelRank < 0) throw new ArgumentException("Supply a valid Keygen release channel.", nameof(options));

        var query = new List<string> { "channel=" + this.options.Channel };
        if (this.options.Product is { } product) query.Add($"product={product:D}");
        if (this.options.Package is { } package) query.Add("package=" + Uri.EscapeDataString(package));
        if (this.options.Constraint is { } constraint) query.Add("constraint=" + Uri.EscapeDataString(constraint));
        upgradeQuery = string.Join('&', query);
    }

    internal override async ValueTask<UpdateManifestLocation?> LocateAsync(UpdateCheck check, UpdateHttp http, CancellationToken token)
    {
        var current = Uri.EscapeDataString(check.CurrentVersion);
        using var response = await http.GetAsync(new Uri(account, $"releases/{current}/upgrade?{upgradeQuery}"),
            token, Configure, HttpStatusCode.NotFound).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;

        var release = (await UpdateHttp.ReadJsonAsync(response, KeygenUpdateJson.Default.KeygenReleaseDocument,
            MaximumReleaseBytes, "Keygen release response", token).ConfigureAwait(false)).Data;
        var attributes = release.Attributes;
        var actualChannel = ChannelRank(attributes.Channel);
        var version = UpdateVersion.Parse(attributes.Version);
        if (release.Type != "releases" || release.Id == Guid.Empty || attributes.Status != "PUBLISHED" ||
            actualChannel < 0 || (channelRank == DevelopmentChannel ? actualChannel != DevelopmentChannel : actualChannel > channelRank) ||
            actualChannel == 0 && version.IsPrerelease)
            throw new InvalidDataException("The Keygen release metadata does not match the requested channel or publication state.");
        if (version.CompareTo(UpdateVersion.Parse(check.CurrentVersion)) <= 0) return null;

        var filename = options.ManifestAssetName is { } name ? name(check) : $"latest-{check.Target}.json";
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        if (filename is "." or ".." || filename.Any(char.IsControl) || filename.Contains('\\'))
            throw new ArgumentException("Supply a valid Keygen manifest filename.");
        var manifest = new Uri(account, $"releases/{release.Id:D}/artifacts/{Uri.EscapeDataString(filename)}");
        return new(manifest, Configure, attributes.Version, AllowMissing: true);
    }

    internal override bool CanFallbackAfterHttpError(HttpStatusCode? status) =>
        status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);

    internal override ConfigureUpdateRequest? ConfigureArtifactRequest(Uri uri)
    {
        if (!UpdateManifest.IsHttps(uri) || uri.IdnHost != account.IdnHost || uri.Port != account.Port ||
            uri.Query.Length != 0 || !uri.AbsolutePath.StartsWith(account.AbsolutePath, StringComparison.Ordinal)) return null;
        var path = uri.AbsolutePath.AsSpan(account.AbsolutePath.Length);
        if (path.StartsWith("artifacts/") && IsUuid(path["artifacts/".Length..])) return Configure;
        if (!path.StartsWith("releases/")) return null;
        path = path["releases/".Length..];
        var separator = path.IndexOf('/');
        if (separator <= 0 || !IsUuid(path[..separator])) return null;
        var artifact = path[(separator + 1)..];
        return artifact.StartsWith("artifacts/") && IsUuid(artifact["artifacts/".Length..]) ? Configure : null;
    }

    private async ValueTask Configure(HttpRequestMessage request, CancellationToken token)
    {
        request.Headers.Accept.ParseAdd(JsonApi);
        if (options.AccessToken is { } getToken && await getToken(token).ConfigureAwait(false) is { Length: > 0 } accessToken)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        else if (options.LicenseKey is { } getLicense && await getLicense(token).ConfigureAwait(false) is { Length: > 0 } license)
            request.Headers.Authorization = new AuthenticationHeaderValue("License", license);
    }

    private static bool IsUuid(ReadOnlySpan<char> value) =>
        value.Length == 36 && Guid.TryParseExact(value, "D", out var guid) && guid != Guid.Empty;

    private static int ChannelRank(string? channel) => channel switch
    {
        "stable" => 0,
        "rc" => 1,
        "beta" => 2,
        "alpha" => 3,
        "dev" => DevelopmentChannel,
        _ => -1
    };
}

internal sealed record KeygenReleaseDocument(KeygenRelease Data);
internal sealed record KeygenRelease(Guid Id, string Type, KeygenReleaseAttributes Attributes);
internal sealed record KeygenReleaseAttributes(string Version, string Channel, string Status);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(KeygenReleaseDocument))]
internal sealed partial class KeygenUpdateJson : JsonSerializerContext;
