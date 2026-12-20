using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises license-aware Keygen discovery and signed asset downloads.</summary>
public sealed class KeygenUpdateSourceTests
{
    private const string AppId = "org.sharpite.updater-probe";
    private const string Target = "linux-x64-appimage";
    private const string Account = "notes-example";
    private const string AccountPath = "/v1/accounts/" + Account;
    private const string UpgradePath = AccountPath + "/releases/1.0.0/upgrade";
    private const string ReleaseId = "00b0de77-8a2c-43d9-9116-a57c978d2408";
    private const string ArtifactId = "1b7a9103-8ef2-4c5c-bfb6-2a44dbda0807";
    private const string ManifestPath = AccountPath + "/releases/" + ReleaseId + "/artifacts/latest-" + Target + ".json";
    private const string ArtifactPath = AccountPath + "/artifacts/" + ArtifactId;
    private static readonly Uri Api = new("https://api.keygen.sh");
    private static readonly byte[] Package = "packaged release"u8.ToArray();

    /// <summary>Either credential type can check the licensed release and download assets without forwarding credentials to storage.</summary>
    /// <param name="useBearer">Whether the account uses a runtime access token rather than a license key.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeygenChecksUpgradeAndKeepsCredentialsOnItsApi(bool useBearer)
    {
        var product = Guid.Parse("da32ff66-3af4-4c0f-b4f3-6ddde0ede554");
        const string fixtureCredential = "fixture-authorization";
        const string currentVersion = "1.0.0+build.1";
        var api = new Uri("https://updates.example/custom/v1/");
        var manifestCdn = new Uri("https://cdn.example/manifest");
        var packageCdn = new Uri("https://cdn.example/package");
        var signedArtifact = new Uri(api, ArtifactPath["/v1/".Length..]);
        var source = new KeygenUpdateSource(Account, new()
        {
            ApiBase = api, Product = product, Package = "notes",
            Channel = "beta", Constraint = "1+example",
            AccessToken = _ => ValueTask.FromResult(useBearer ? fixtureCredential : null),
            LicenseKey = _ => !useBearer ? ValueTask.FromResult<string?>(fixtureCredential)
                : throw new InvalidOperationException("The license key should not be requested when a token is available.")
        });
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var requested = new List<Uri>();
        using var client = Client(request =>
        {
            var uri = request.RequestUri!;
            requested.Add(uri);
            if (uri.Host == manifestCdn.Host)
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Empty(request.Headers.Accept);
                return Bytes(uri == manifestCdn ? Sign(key, "1.1.0", signedArtifact) : Package);
            }
            Assert.True(request.Headers.Authorization is { } authorization &&
                authorization.Scheme == (useBearer ? "Bearer" : "License") && authorization.Parameter == fixtureCredential);
            Assert.Equal("application/vnd.api+json", Assert.Single(request.Headers.Accept).MediaType);
            if (uri.AbsolutePath.EndsWith("/upgrade", StringComparison.Ordinal)) return Json(Release());
            return Redirect(uri == signedArtifact ? packageCdn : manifestCdn);
        });
        var updater = new AppUpdater(AppId, Target, currentVersion, [source], key.ExportSubjectPublicKeyInfoPem(), client);
        var token = TestContext.Current.CancellationToken;
        var release = Assert.IsType<AppUpdate>(await updater.CheckAsync(token));
        Assert.Equal("1.1.0", release.Version);
        Assert.Equal("Signed Keygen release", release.Notes);

        var temporary = Directory.CreateTempSubdirectory("sharpite-keygen-test-");
        var destination = Path.Combine(temporary.FullName, "release.AppImage");
        try
        {
            await updater.DownloadAsync(release, destination, cancellationToken: token);
            Assert.Equal(Package, await File.ReadAllBytesAsync(destination, token));
        }
        finally
        {
            File.Delete(destination);
            temporary.Delete();
        }
        Assert.Equal([
            new Uri(api, $"accounts/{Account}/releases/1.0.0%2Bbuild.1/upgrade?channel=beta&product={product:D}&package=notes&constraint=1%2Bexample"),
            new Uri(api, ManifestPath["/v1/".Length..]), manifestCdn, signedArtifact, packageCdn
        ], requested);
    }

    /// <summary>Keygen has no eligible update when the upgrade route or release manifest is missing.</summary>
    /// <param name="manifestMissing">Whether the server finds an upgrade but no manifest for the current package.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeygenReturnsNoUpdateWhenReleaseOrManifestIsMissing(bool manifestMissing)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var requested = new List<Uri>();
        using var client = Client(request =>
        {
            Assert.Null(request.Headers.Authorization);
            requested.Add(request.RequestUri!);
            return manifestMissing && request.RequestUri!.AbsolutePath == UpgradePath
                ? Json(Release()) : new(HttpStatusCode.NotFound);
        });
        Assert.Null(await Create(key, client, new KeygenUpdateSource(Account)).CheckAsync(TestContext.Current.CancellationToken));
        var upgrade = new Uri(Api, UpgradePath + "?channel=stable");
        Assert.Equal(manifestMissing ? [upgrade, new Uri(Api, ManifestPath)] : [upgrade], requested);
    }

    /// <summary>A license denial is reported even when there is a second discovery source.</summary>
    /// <param name="status">The denial returned by the API.</param>
    /// <param name="atManifest">Whether the API denies access to the manifest after finding a release.</param>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    public async Task KeygenDenialStopsTheCheck(HttpStatusCode status, bool atManifest)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(request => atManifest && request.RequestUri!.AbsolutePath == UpgradePath
            ? Json(Release()) : new(status));
        var updater = Create(key, client, new KeygenUpdateSource(Account),
            UpdateSource.Resolve((_, _) => throw new InvalidOperationException("The next source must not run after a license denial.")));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => updater.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal(status, error.StatusCode);
    }

    /// <summary>A release must be published in an eligible channel and agree with the signed manifest version.</summary>
    /// <param name="status">The release status.</param>
    /// <param name="channel">The release channel.</param>
    /// <param name="version">The release metadata version.</param>
    [Theory]
    [InlineData("DRAFT", "stable", "1.1.0")]
    [InlineData("PUBLISHED", "dev", "1.1.0-dev.1")]
    [InlineData("PUBLISHED", "stable", "1.1.0-beta.1")]
    [InlineData("PUBLISHED", "stable", "1.2.0")]
    public async Task KeygenRejectsIneligibleOrMismatchedMetadata(string status, string channel, string version)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var apiCalls = 0;
        using var client = Client(request =>
        {
            apiCalls++;
            return request.RequestUri!.AbsolutePath == UpgradePath ? Json(Release(version, channel, status))
                : Bytes(Sign(key, "1.1.0", new Uri(Api, ArtifactPath)));
        });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Create(key, client, new KeygenUpdateSource(Account)).CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal(version == "1.2.0" ? 2 : 1, apiCalls);
    }

    /// <summary>Credentials are restricted to artifact ID routes at the configured account and API origin.</summary>
    [Fact]
    public void KeygenCredentialScopeRejectsNonAccountArtifactRoutes()
    {
        var source = new KeygenUpdateSource(Account);
        Assert.NotNull(source.ConfigureArtifactRequest(new Uri(Api, ArtifactPath)));
        Assert.NotNull(source.ConfigureArtifactRequest(new Uri(Api, $"{AccountPath}/releases/{ReleaseId}/artifacts/{ArtifactId}")));
        foreach (var untrusted in new[]
        {
            new Uri("https://keygen.example" + ArtifactPath),
            new Uri(Api, $"/v1/accounts/another/artifacts/{ArtifactId}"),
            new Uri(Api, ArtifactPath + "?auth=other"),
            new Uri(Api, ArtifactPath + "/other"),
            new Uri(Api, AccountPath + "/licenses/" + ArtifactId),
            new Uri(Api, AccountPath + "/artifacts/not-an-id"),
            new Uri(Api, AccountPath + "/artifacts/%2e%2e/licenses")
        }) Assert.Null(source.ConfigureArtifactRequest(untrusted));
    }

    /// <summary>A missing redirected blob is a download error, rather than a successful check with no update.</summary>
    [Fact]
    public async Task KeygenMissingManifestAtStorageFailsTheCheck()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(request => request.RequestUri!.AbsolutePath switch
        {
            UpgradePath => Json(Release()),
            ManifestPath => Redirect(new Uri("https://cdn.example/missing")),
            _ => new(HttpStatusCode.NotFound)
        });
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(key, client, new KeygenUpdateSource(Account)).CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
    }

    private static AppUpdater Create(ECDsa key, HttpClient client, params UpdateSource[] sources) =>
        new(AppId, Target, "1.0.0", sources, key.ExportSubjectPublicKeyInfoPem(), client);

    private static byte[] Sign(ECDsa key, string version, Uri artifact) =>
        new UpdateManifest(1, AppId, Target, version, artifact.AbsoluteUri, Package.Length,
            Convert.ToHexString(SHA256.HashData(Package)), "Signed Keygen release").Sign(key);

    private static string Release(string version = "1.1.0", string channel = "stable", string status = "PUBLISHED") =>
        $$"""{"data":{"type":"releases","id":"{{ReleaseId}}","attributes":{"version":"{{version}}","channel":"{{channel}}","status":"{{status}}"} } }""";

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };
    private static HttpResponseMessage Bytes(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    private static HttpResponseMessage Redirect(Uri url) => new(HttpStatusCode.SeeOther) { Headers = { Location = url } };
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
