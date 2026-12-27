using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks Wails discovery remains subordinate to Sharpite's signed update envelope.</summary>
public sealed class WailsUpdateSourceTests
{
    private const string AppId = "org.sharpite.wails-probe";
    private const string Target = "linux-x64-appimage";
    private static readonly Uri Endpoint = new("https://updates.example/check/{{platform}}/{{arch}}?tenant=probe");
    private static readonly Uri Artifact = new("https://updates.example/releases/release.AppImage");
    private static readonly byte[] Package = "signed package"u8.ToArray();

    /// <summary>The Wails document locates an exact signed Sharpite sidecar and artifact.</summary>
    [Fact]
    public async Task DiscoveryUsesSignedSidecarAndExactArtifactBinding()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sidecar = new Uri("https://updates.example/releases/signed.json");
        var signed = Sign(key, "1.1.0", Artifact);
        var requests = new List<Uri>();
        using var client = Client(request =>
        {
            var uri = Assert.IsType<Uri>(request.RequestUri);
            requests.Add(uri);
            if (uri == sidecar) return Bytes(signed);
            if (uri == Artifact) return Bytes(Package);
            Assert.Equal("/check/linux/amd64", uri.AbsolutePath);
            Assert.Contains("version=1.0.0", uri.Query);
            Assert.Contains("channel=stable", uri.Query);
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            return Json(new
            {
                schemaVersion = 1,
                version = "v1.1.0",
                channel = "stable",
                artifacts = new[] { new { url = "../../releases/release.AppImage", platform = "linux", arch = "amd64", size = Package.Length } },
                metadata = new { sharpite = new { manifest = sidecar.AbsoluteUri, target = Target, artifact = Artifact.AbsoluteUri } }
            });
        });

        var source = new WailsUpdateSource(Endpoint, "stable");
        var updater = new AppUpdater(AppId, Target, "1.0.0", [source], key.ExportSubjectPublicKeyInfoPem(), client);
        var update = Assert.IsType<AppUpdate>(await updater.CheckAsync(TestContext.Current.CancellationToken));

        Assert.Equal("1.1.0", update.Version);
        Assert.Equal(Artifact, update.Uri);
        Assert.Equal([new Uri("https://updates.example/check/linux/amd64?tenant=probe&version=1.0.0&channel=stable"), sidecar], requests);
        var fixture = Directory.CreateTempSubdirectory("sharpite-wails-update-");
        var destination = Path.Combine(fixture.FullName, "signed.AppImage");
        try
        {
            await updater.DownloadAsync(update, destination, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(Package, await File.ReadAllBytesAsync(destination, TestContext.Current.CancellationToken));
            Assert.Equal(Artifact, requests[^1]);
        }
        finally
        {
            File.Delete(destination);
            fixture.Delete();
        }
    }

    /// <summary>A shared feed selects the signed package target even when an alternate package appears first.</summary>
    [Theory]
    [InlineData("windows", true)]
    [InlineData("linux", false)]
    public async Task SharedFeedSelectsMappedArtifactForMatchingPlatform(string platform, bool expectedUpdate)
    {
        const string target = "win-x86-msi";
        const string alternative = "win-x86-nsis";
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var artifact = new Uri("https://updates.example/releases/release.msi");
        var otherArtifact = new Uri("https://updates.example/releases/setup.exe");
        var sidecar = new Uri("https://updates.example/releases/msi.json");
        var signed = new UpdateManifest(1, AppId, target, "1.1.0", artifact.AbsoluteUri, Package.Length,
            Convert.ToHexString(SHA256.HashData(Package))).Sign(key);
        var requests = new List<Uri>();
        using var client = Client(request =>
        {
            var uri = Assert.IsType<Uri>(request.RequestUri);
            requests.Add(uri);
            if (uri == sidecar) return Bytes(signed);
            Assert.Equal("/check/windows/386", uri.AbsolutePath);
            return Json(new
            {
                version = "1.1.0",
                artifacts = new[]
                {
                    new { url = otherArtifact.AbsoluteUri, platform = "windows", arch = "386", size = Package.Length },
                    new { url = artifact.AbsoluteUri, platform, arch = "386", size = Package.Length }
                },
                metadata = new
                {
                    sharpite = new
                    {
                        targets = new Dictionary<string, object>
                        {
                            [alternative] = new { manifest = "https://updates.example/releases/nsis.json", artifact = otherArtifact.AbsoluteUri },
                            [target] = new { manifest = sidecar.AbsoluteUri, artifact = artifact.AbsoluteUri }
                        }
                    }
                }
            });
        });
        var updater = new AppUpdater(AppId, target, "1.0.0", [new WailsUpdateSource(Endpoint)],
            key.ExportSubjectPublicKeyInfoPem(), client);

        var update = await updater.CheckAsync(TestContext.Current.CancellationToken);

        if (expectedUpdate)
        {
            Assert.Equal(artifact, Assert.IsType<AppUpdate>(update).Uri);
            Assert.Equal(sidecar, requests[1]);
            Assert.Equal(2, requests.Count);
        }
        else
        {
            Assert.Null(update);
            Assert.Single(requests);
        }
    }

    /// <summary>A Wails artifact size mismatch fails against the signed sidecar instead of being trusted.</summary>
    [Fact]
    public async Task ArtifactSizeMismatchIsRejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sidecar = new Uri("https://updates.example/releases/signed.json");
        using var client = Client(request => request.RequestUri == sidecar
            ? Bytes(Sign(key, "1.1.0", Artifact))
            : Json(new
            {
                version = "1.1.0",
                artifacts = new[] { new { url = Artifact.AbsoluteUri, platform = "linux", arch = "amd64", size = Package.Length + 1 } },
                metadata = new { sharpite = new { manifest = sidecar.AbsoluteUri, artifact = Artifact.AbsoluteUri } }
            }));
        var updater = new AppUpdater(AppId, Target, "1.0.0", [new WailsUpdateSource(Endpoint)], key.ExportSubjectPublicKeyInfoPem(), client);

        await Assert.ThrowsAsync<InvalidDataException>(() => updater.CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Wails no-release responses and unsigned discovery documents never become updates.</summary>
    [Theory]
    [InlineData(204)]
    [InlineData(404)]
    public async Task NoReleaseResponsesAreIgnored(int status)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(_ => new HttpResponseMessage((HttpStatusCode)status));
        var updater = new AppUpdater(AppId, Target, "1.0.0", [new WailsUpdateSource(Endpoint)], key.ExportSubjectPublicKeyInfoPem(), client);
        Assert.Null(await updater.CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A Wails artifact without a Sharpite sidecar is discovery-only.</summary>
    [Fact]
    public async Task MissingSidecarIsIgnored()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(_ => Json(new
        {
            version = "1.1.0",
            artifacts = new[] { new { url = Artifact.AbsoluteUri, platform = "linux", arch = "amd64", size = Package.Length } }
        }));
        var updater = new AppUpdater(AppId, Target, "1.0.0", [new WailsUpdateSource(Endpoint)], key.ExportSubjectPublicKeyInfoPem(), client);
        Assert.Null(await updater.CheckAsync(TestContext.Current.CancellationToken));
    }

    private static byte[] Sign(ECDsa key, string version, Uri artifact) =>
        new UpdateManifest(1, AppId, Target, version, artifact.AbsoluteUri, Package.Length,
            Convert.ToHexString(SHA256.HashData(Package))).Sign(key);

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new Handler(respond)) { Timeout = Timeout.InfiniteTimeSpan };

    private static HttpResponseMessage Bytes(byte[] value) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(value)
    };

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
