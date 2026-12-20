using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Sharpite;

/// <summary>Options for locating signed manifests in GitHub Releases.</summary>
public sealed record GitHubUpdateOptions
{
    /// <summary>Also considers published prereleases when selecting a release.</summary>
    public bool IncludePrereleases { get; init; }

    /// <summary>The HTTPS REST API base for a GitHub Enterprise instance. Defaults to GitHub.com.</summary>
    public Uri? ApiBase { get; init; }

    /// <summary>Returns a token with contents read access for this repository, or null for anonymous requests.</summary>
    /// <remarks>Obtain private repository credentials at runtime. The updater does not forward tokens on redirects.</remarks>
    public Func<CancellationToken, ValueTask<string?>>? AccessToken { get; init; }

    /// <summary>Returns the manifest asset name for the check. Defaults to <c>latest-{target}.json</c>.</summary>
    public Func<UpdateCheck, string>? ManifestAssetName { get; init; }
}

/// <summary>Discovers Sharpite signed manifests attached to published GitHub releases.</summary>
public sealed class GitHubUpdateSource : UpdateSource
{
    private const int PageSize = 20;
    private const int MaximumReleaseBytes = 8 * 1024 * 1024;
    private readonly Uri releases;
    private readonly Uri assets;
    private readonly GitHubUpdateOptions options;

    /// <summary>Configures a GitHub release repository.</summary>
    /// <param name="repository">The repository in <c>owner/repo</c> form.</param>
    /// <param name="options">Optional discovery and authentication settings.</param>
    public GitHubUpdateSource(string repository, GitHubUpdateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (repository.Split('/') is not [var owner, var repo] ||
            owner.Length == 0 || !owner.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
            repo is "" or "." or ".." || !repo.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new ArgumentException("Supply a GitHub repository in owner/repo form.", nameof(repository));

        this.options = options ?? new();
        var api = this.options.ApiBase ?? new Uri("https://api.github.com/");
        if (!UpdateManifest.IsHttps(api) || api.Query.Length != 0)
            throw new ArgumentException("The GitHub API base must be an HTTPS URL without a query.", nameof(options));
        api = new(api.AbsoluteUri.TrimEnd('/') + "/");
        releases = new(api, $"repos/{owner}/{repo}/releases");
        assets = new(releases.AbsoluteUri + "/assets/");
    }

    internal override async ValueTask<UpdateManifestLocation?> LocateAsync(UpdateCheck check, UpdateHttp http, CancellationToken token)
    {
        var assetName = options.ManifestAssetName is { } chooseName ? chooseName(check) : $"latest-{check.Target}.json";
        ArgumentException.ThrowIfNullOrWhiteSpace(assetName);
        var best = UpdateVersion.Parse(check.CurrentVersion);
        UpdateManifestLocation? found = null;
        if (!options.IncludePrereleases)
        {
            using var latest = await http.GetAsync(new Uri(releases.AbsoluteUri + "/latest"), token, ConfigureMetadata,
                HttpStatusCode.NotFound).ConfigureAwait(false);
            if (latest.StatusCode == HttpStatusCode.OK)
                Consider(await ReadAsync(latest, GitHubUpdateJson.Default.GitHubRelease, token).ConfigureAwait(false));
            else
            {
                // GitHub also returns 404 when the repository is absent or unreadable.
                // The list endpoint distinguishes those cases from a repository with no stable release.
                using var list = await http.GetAsync(new Uri(releases.AbsoluteUri + "?per_page=1"), token, ConfigureMetadata)
                    .ConfigureAwait(false);
                await ReadAsync(list, GitHubUpdateJson.Default.GitHubReleaseArray, token).ConfigureAwait(false);
            }
            return found;
        }

        for (var page = 1; ; page++)
        {
            var uri = new Uri(FormattableString.Invariant($"{releases.AbsoluteUri}?per_page={PageSize}&page={page}"));
            using var response = await http.GetAsync(uri, token, ConfigureMetadata).ConfigureAwait(false);
            foreach (var release in await ReadAsync(response, GitHubUpdateJson.Default.GitHubReleaseArray, token).ConfigureAwait(false))
                Consider(release);
            // Compose the next request under our configured API. Pagination headers never supply a credential destination.
            if (!response.Headers.TryGetValues("Link", out var links) ||
                !links.Any(link => link.Contains("rel=\"next\"", StringComparison.Ordinal))) return found;
        }

        void Consider(GitHubRelease? release)
        {
            if (release is null) throw new InvalidDataException("The GitHub release response contains a missing entry.");
            if (release.Draft || release.Prerelease && !options.IncludePrereleases) return;
            var tag = release.TagName;
            var version = tag.StartsWith('v') ? tag[1..] : tag;
            if (UpdateVersion.TryParse(version) is not { } parsed || parsed.CompareTo(best) <= 0 ||
                parsed.IsPrerelease && !options.IncludePrereleases) return;

            var matching = release.Assets.Where(asset => asset is { State: "uploaded" } && asset.Name == assetName).Take(2).ToArray();
            if (matching.Length == 0) return;
            if (matching.Length != 1 || matching[0].Id <= 0 || matching[0].Size > UpdateManifest.MaximumEnvelopeBytes)
                throw new InvalidDataException("The GitHub release has invalid manifest asset metadata.");

            found = new(new Uri(assets, matching[0].Id.ToString(CultureInfo.InvariantCulture)), ConfigureAsset, version);
            best = parsed;
        }
    }

    internal override ConfigureUpdateRequest? ConfigureArtifactRequest(Uri uri)
    {
        if (!UpdateManifest.IsHttps(uri) || uri.IdnHost != assets.IdnHost || uri.Port != assets.Port || uri.Query.Length != 0 ||
            !uri.AbsolutePath.StartsWith(assets.AbsolutePath, StringComparison.OrdinalIgnoreCase)) return null;
        return long.TryParse(uri.AbsolutePath.AsSpan(assets.AbsolutePath.Length), NumberStyles.None,
            CultureInfo.InvariantCulture, out var id) && id > 0 ? ConfigureAsset : null;
    }

    private ValueTask ConfigureMetadata(HttpRequestMessage request, CancellationToken token) =>
        Configure(request, "application/vnd.github+json", token);

    private ValueTask ConfigureAsset(HttpRequestMessage request, CancellationToken token) =>
        Configure(request, "application/octet-stream", token);

    private async ValueTask Configure(HttpRequestMessage request, string accept, CancellationToken token)
    {
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (options.AccessToken is { } getToken && await getToken(token).ConfigureAwait(false) is { Length: > 0 } accessToken)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }

    private static Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, CancellationToken token) =>
        UpdateHttp.ReadJsonAsync(response, type, MaximumReleaseBytes, "GitHub release response", token);
}

internal sealed record GitHubRelease(string TagName, bool Draft, bool Prerelease, GitHubAsset[] Assets);
internal sealed record GitHubAsset(long Id, string Name, string State, long Size);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(GitHubRelease))]
[JsonSerializable(typeof(GitHubRelease[]))]
internal sealed partial class GitHubUpdateJson : JsonSerializerContext;
