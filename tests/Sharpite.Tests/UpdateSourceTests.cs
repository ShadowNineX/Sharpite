using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises update discovery separately from the publisher's signed release.</summary>
public sealed class UpdateSourceTests
{
    private const string AppId = "org.sharpite.updater-probe";
    private const string Target = "linux-x64-appimage";
    private const string Repository = "owner/packaged-app";
    private const string ManifestName = "latest-linux-x64-appimage.json";
    private const string ReleasePath = "/repos/" + Repository + "/releases";
    private const string AssetPath = ReleasePath + "/assets/";
    private static readonly Uri Feed = new("https://updates.example/latest.json");
    private static readonly Uri Artifact = new("https://downloads.example/packaged-release");
    private static readonly byte[] Package = "packaged release"u8.ToArray();

    /// <summary>A private repository can redirect a signed manifest and artifact without forwarding authorization.</summary>
    [Fact]
    public async Task PrivateGitHubManifestAndPackageRedirectsDropCredentials()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var api = new Uri("https://git.example/api/v3");
        var signedArtifact = new Uri(api.AbsoluteUri + AssetPath + "86");
        var signed = Sign(key, "1.1.0", signedArtifact);
        var cdnFeed = new Uri("https://release.example/manifest");
        const string credential = "fixture-access";
        var tokenCalls = 0;
        var source = new GitHubUpdateSource(Repository, new()
        {
            ApiBase = api,
            AccessToken = _ =>
            {
                tokenCalls++;
                return ValueTask.FromResult<string?>(credential);
            }
        });
        var requests = new List<Uri>();
        using var client = Client(request =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri);
            if (uri.IdnHost != api.IdnHost)
            {
                Assert.Null(request.Headers.Authorization);
                Assert.False(request.Headers.Contains("X-GitHub-Api-Version"));
                return Bytes(uri == cdnFeed ? signed : Package);
            }
            Assert.True(request.Headers.Authorization is { Scheme: "Bearer" } authorization && authorization.Parameter == credential);
            Assert.Equal("2022-11-28", Assert.Single(request.Headers.GetValues("X-GitHub-Api-Version")));
            var accept = Assert.Single(request.Headers.Accept).MediaType;
            if (uri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal))
            {
                Assert.Equal("/api/v3" + ReleasePath + "/latest", uri.AbsolutePath);
                Assert.Equal("application/vnd.github+json", accept);
                return Json(Release("v1.1.0", Assets(Asset(47), Asset(48, "latest-win-x64-exe.json"))));
            }
            Assert.Equal("application/octet-stream", accept);
            return Redirect(uri == signedArtifact ? Artifact : cdnFeed);
        });
        var updater = Create(key, client, source);
        var token = TestContext.Current.CancellationToken;
        var release = Assert.IsType<AppUpdate>(await updater.CheckAsync(token));
        Assert.Equal("1.1.0", release.Version);
        Assert.Same(source, release.Source);
        var temporary = Directory.CreateTempSubdirectory("sharpite-release-test-");
        try
        {
            var destination = Path.Combine(temporary.FullName, "package.AppImage");
            await updater.DownloadAsync(release, destination, cancellationToken: token);
            Assert.Equal(Package, await File.ReadAllBytesAsync(destination, token));
            File.Delete(destination);
        }
        finally { temporary.Delete(); }
        Assert.Equal(3, tokenCalls);
        Assert.Equal([
            new Uri(api.AbsoluteUri + ReleasePath + "/latest"),
            new Uri(api.AbsoluteUri + AssetPath + "47"),
            cdnFeed, signedArtifact, Artifact
        ], requests);
    }

    /// <summary>Prerelease discovery follows pagination on the configured repository and uses semantic version order.</summary>
    [Fact]
    public async Task PrereleaseDiscoverySelectsHighestMatchingSemanticVersion()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var source = new GitHubUpdateSource(Repository, new()
        {
            IncludePrereleases = true,
            ManifestAssetName = check => "preview-" + check.Target + ".json"
        });
        var custom = "preview-" + Target + ".json";
        using var client = Client(request =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("api.github.com", uri.IdnHost);
            if (uri.Query == "?per_page=20&page=1")
            {
                var response = Json($"[{Release("v1.4.0", Assets(Asset(1, custom)), draft: true)}, " +
                    $"{Release("v1.3.1", Assets(Asset(2)))}, {Release("v1.3.0-beta.2", Assets(Asset(3, custom)), prerelease: true)}]");
                response.Headers.Add("Link", "<https://unrelated.example/page/2>; rel=\"next\"");
                return response;
            }
            if (uri.Query == "?per_page=20&page=2")
                return Json($"[{Release("v1.3.0-beta.10", Assets(Asset(4, custom)), prerelease: true)}]");
            Assert.Equal(AssetPath + "4", uri.AbsolutePath);
            return Bytes(Sign(key, "1.3.0-beta.10", Artifact));
        });
        var result = Assert.IsType<AppUpdate>(await Create(key, client, source).CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal("1.3.0-beta.10", result.Version);
    }

    /// <summary>Drafts, prereleases and releases without a supported package are skipped by the stable source.</summary>
    /// <param name="scenario">The stable endpoint response to exercise.</param>
    [Theory]
    [InlineData("missing")]
    [InlineData("different-target")]
    [InlineData("prerelease")]
    [InlineData("prerelease-tag")]
    [InlineData("draft")]
    [InlineData("old")]
    public async Task StableSourceIgnoresUnusableReleaseMetadata(string scenario)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(request =>
        {
            if (scenario == "missing" && request.RequestUri!.AbsolutePath == ReleasePath)
                return Json("[]");
            Assert.Equal(ReleasePath + "/latest", request.RequestUri!.AbsolutePath);
            return scenario switch
            {
                "missing" => new(HttpStatusCode.NotFound),
                "different-target" => Json(Release("v1.1.0", Assets(Asset(1, "latest-win-x64-exe.json")))),
                "prerelease" => Json(Release("v1.1.0", Assets(Asset(1)), prerelease: true)),
                "prerelease-tag" => Json(Release("v1.1.0-beta.1", Assets(Asset(1)))),
                "draft" => Json(Release("v1.1.0", Assets(Asset(1)), draft: true)),
                _ => Json(Release("v1.0.0", Assets(Asset(1))))
            };
        });
        Assert.Null(await Create(key, client, new GitHubUpdateSource(Repository)).CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A repository the current app cannot read reports a failure instead of an up-to-date result.</summary>
    [Fact]
    public async Task UnreadableGitHubRepositorySurfacesTheHttpFailure()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(_ => new(HttpStatusCode.NotFound));
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(key, client, new GitHubUpdateSource(Repository)).CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
    }

    /// <summary>GitHub tag and asset metadata only locate the release, which still needs matching signed contents.</summary>
    /// <param name="signedVersion">A version inconsistent with the GitHub release or null for an unsigned body.</param>
    [Theory]
    [InlineData("1.2.0")]
    [InlineData(null)]
    public async Task GitHubRejectsAReleaseWithWrongOrMissingAuthentication(string? signedVersion)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(request => request.RequestUri!.AbsolutePath == ReleasePath + "/latest"
            ? Json(Release("v1.1.0", Assets(Asset(1))))
            : Bytes(signedVersion is null ? "{}"u8.ToArray() : Sign(key, signedVersion, Artifact)));
        var updater = Create(key, client, new GitHubUpdateSource(Repository));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Fallback keeps source order, passes the installed package context, and stops after the first verified release.</summary>
    [Fact]
    public async Task ChainSkipsUnavailableOrEmptySources()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var offline = new Uri("https://offline.example/latest.json");
        var visited = new List<Uri>();
        using var client = Client(request =>
        {
            var uri = request.RequestUri!;
            visited.Add(uri);
            return uri == offline ? new(HttpStatusCode.ServiceUnavailable) : Bytes(Sign(key, "1.1.0", Artifact));
        });
        var managed = UpdateSource.Resolve((check, _) =>
        {
            Assert.Equal(new(AppId, Target, "1.0.0"), check);
            return ValueTask.FromResult<Uri?>(Feed);
        });
        var updater = Create(key, client, UpdateSource.Resolve((_, _) => ValueTask.FromResult<Uri?>(null)),
            UpdateSource.Https(offline), managed, UpdateSource.Resolve((_, _) => throw new InvalidOperationException()));
        var release = Assert.IsType<AppUpdate>(await updater.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Same(managed, release.Source);
        Assert.Equal([offline, Feed], visited);
    }

    /// <summary>An invalid signed-feed response fails the check even when another source is available.</summary>
    [Fact]
    public async Task ChainSurfacesAnInvalidManifest()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(request =>
        {
            Assert.Equal(Feed, request.RequestUri);
            return Json("{}");
        });
        var updater = Create(key, client, UpdateSource.Https(Feed),
            UpdateSource.Resolve((_, _) => throw new InvalidOperationException()));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>The source never supplies GitHub authorization for another repository or host.</summary>
    /// <param name="url">An artifact address outside the authenticated repository's asset route.</param>
    [Theory]
    [InlineData("https://api.github.com/repos/owner/different/releases/assets/5")]
    [InlineData("https://api.github.com/repos/owner/packaged-app/releases/assets/5/extra")]
    [InlineData("https://mirror.example/repos/owner/packaged-app/releases/assets/5")]
    [InlineData("https://api.github.com:8443/repos/owner/packaged-app/releases/assets/5")]
    [InlineData("https://api.github.com/repos/owner/packaged-app/releases/assets/5?alt=1")]
    [InlineData("http://api.github.com/repos/owner/packaged-app/releases/assets/5")]
    public void GitHubCredentialScopeMatchesOnlyItsAssetRoute(string url)
    {
        var source = new GitHubUpdateSource(Repository);
        Assert.Null(source.ConfigureArtifactRequest(new Uri(url)));
        Assert.NotNull(source.ConfigureArtifactRequest(new Uri("https://api.github.com" + AssetPath + "5")));
    }

    /// <summary>Custom discovery shares the updater cancellation and HTTPS validation.</summary>
    [Fact]
    public async Task CustomDiscoveryHonorsCancellationAndHttps()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(_ => throw new InvalidOperationException("No requests should be sent."));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var cancelled = Create(key, client, UpdateSource.Resolve((_, _) =>
        {
            cancellation.Cancel();
            return ValueTask.FromResult<Uri?>(null);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.CheckAsync(cancellation.Token));
        var insecure = Create(key, client, UpdateSource.Resolve((_, _) => ValueTask.FromResult<Uri?>(new Uri("http://insecure.example/feed"))));
        await Assert.ThrowsAsync<ArgumentException>(() => insecure.CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>AppCast selects the newest matching target and verifies its signed artifact metadata.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppCastRequiresMatchingSignedArtifact(bool mismatch)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var feed = new Uri("https://updates.example/appcast.xml");
        var xml = """
            <rss xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle" xmlns:s="https://sharpite.dev/xml-namespaces/update"><channel>
              <item><enclosure sparkle:version="1.1.5" s:target="linux-x64-appimage" /></item>
              <item>
                <sparkle:shortVersionString>1.2.0</sparkle:shortVersionString>
                <enclosure sparkle:version="8" s:target="osx-arm64" />
                <enclosure sparkle:version="8" sparkle:os="linux" s:target="linux-x64-appimage" s:manifest="https://updates.example/manifest" url="https://downloads.example/packaged-release" />
              </item>
              <item><enclosure sparkle:version="2.0.0-beta.1" s:target="linux-x64-appimage" s:manifest="https://updates.example/preview" url="https://downloads.example/preview" /></item>
              <item><enclosure sparkle:version="2.0.0" sparkle:os="windows" s:target="linux-x64-appimage" s:manifest="https://updates.example/wrong" url="https://downloads.example/wrong" /></item>
              <item><enclosure sparkle:version="1.1.0" s:target="linux-x64-appimage" s:manifest="https://updates.example/old" url="https://downloads.example/old" /></item>
            </channel></rss>
            """;
        using var client = Client(request => request.RequestUri == feed ? Json(xml) :
            Bytes(Sign(key, "1.2.0", mismatch ? new Uri("https://downloads.example/other") : Artifact)));
        var updater = Create(key, client, new AppCastUpdateSource(feed));
        if (mismatch)
            await Assert.ThrowsAsync<InvalidDataException>(() => updater.CheckAsync(TestContext.Current.CancellationToken));
        else
            Assert.Equal("1.2.0", Assert.IsType<AppUpdate>(await updater.CheckAsync(TestContext.Current.CancellationToken)).Version);
    }

    /// <summary>Metadata for a broken latest release cannot cause a downgrade to a different enclosure.</summary>
    [Fact]
    public async Task AppCastRejectsMissingManifestOnNewestRelease()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var xml = """
            <rss xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle" xmlns:s="https://sharpite.dev/xml-namespaces/update"><channel>
              <item><enclosure sparkle:version="1.2.0" s:target="linux-x64-appimage" s:manifest="https://updates.example/manifest" url="https://downloads.example/packaged-release" /></item>
              <item><enclosure sparkle:version="1.3.0" s:target="linux-x64-appimage" url="https://downloads.example/new" /></item>
            </channel></rss>
            """;
        using var client = Client(request => request.RequestUri == Feed ? Json(xml) : Bytes(Sign(key, "1.2.0", Artifact)));
        var updater = Create(key, client, new AppCastUpdateSource(Feed));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>AppCast rejects DTDs before it can discover a release.</summary>
    [Fact]
    public async Task AppCastRejectsDtd()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(_ => Json("<!DOCTYPE rss [<!ENTITY x 'test'>]><rss><channel>&x;</channel></rss>"));
        var updater = Create(key, client, new AppCastUpdateSource(Feed));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.CheckAsync(TestContext.Current.CancellationToken));
    }

    private static AppUpdater Create(ECDsa key, HttpClient client, params UpdateSource[] sources) =>
        new(AppId, Target, "1.0.0", sources, key.ExportSubjectPublicKeyInfoPem(), client);

    private static byte[] Sign(ECDsa key, string version, Uri url) =>
        new UpdateManifest(1, AppId, Target, version, url.AbsoluteUri, Package.Length,
            Convert.ToHexString(SHA256.HashData(Package)), "Verified release notes").Sign(key);

    private static string Release(string tag, string assets, bool prerelease = false, bool draft = false) =>
        $$"""{"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},"assets":{{assets}}}""";

    private static string Asset(int id, string name = ManifestName) =>
        $$"""{"id":{{id}},"name":"{{name}}","state":"uploaded","size":512}""";

    private static string Assets(params string[] values) => "[" + string.Join(',', values) + "]";
    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };
    private static HttpResponseMessage Bytes(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    private static HttpResponseMessage Redirect(Uri url) => new(HttpStatusCode.Found) { Headers = { Location = url } };
    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new Handler(respond));

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }
}
