using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Verifies signed release feeds and the download transaction.</summary>
public sealed class AppUpdaterTests
{
    private const string AppId = "org.sharpite.updater-probe";
    private const string Target = "linux-x64-appimage";
    private static readonly Uri Feed = new("https://updates.example/latest.json");
    private static readonly Uri Artifact = new("https://downloads.example/release.AppImage");
    private static readonly byte[] Payload = "packaged release"u8.ToArray();

    /// <summary>Versions are compared by SemVer precedence.</summary>
    /// <param name="installed">The version already installed.</param>
    /// <param name="release">The version in the signed feed.</param>
    /// <param name="available">Whether the update should be offered.</param>
    [Theory]
    [InlineData("1.0.0", "1.1.0", true)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.10", true)]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2", false)]
    [InlineData("1.0.0-rc.2", "1.0.0", true)]
    [InlineData("1.0.0", "1.0.0-rc.2", false)]
    [InlineData("1.0.0+build.1", "1.0.0+build.2", false)]
    [InlineData("10.0.0", "2.0.0", false)]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", true)]
    [InlineData("1.0.0-1", "1.0.0-alpha", true)]
    [InlineData("1.0.0-99999999999999999", "1.0.0-100000000000000000", true)]
    public async Task CheckHonorsSemanticVersionPrecedence(string installed, string release, bool available)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(_ => Ok(Manifest(release).Sign(key)));
        var update = await Create(key, client, installed).CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(available ? release : null, update?.Version);
    }

    /// <summary>The publisher only signs valid release versions.</summary>
    /// <param name="version">An invalid version.</param>
    [Theory]
    [InlineData("01.0.0")]
    [InlineData("1.0")]
    [InlineData("1.0.0-01")]
    [InlineData("1.0.0+")]
    public void PublisherRejectsMalformedSemanticVersions(string version)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<InvalidDataException>(() => Manifest(version).Sign(key));
    }

    /// <summary>A publisher signature authenticates the exact manifest payload.</summary>
    [Fact]
    public async Task CheckRejectsAChangedPayloadAndAnUnrecognizedPublisher()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var original = Manifest().Sign(key);
        var envelope = System.Text.Json.JsonSerializer.Deserialize(original, UpdateManifestJson.Default.SignedUpdateManifest)!;
        var payloadOffset = envelope.Payload.AsSpan().IndexOf("1.1.0"u8);
        Assert.True(payloadOffset >= 0);
        envelope.Payload[payloadOffset] = (byte)'9';
        var tampered = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(envelope, UpdateManifestJson.Default.SignedUpdateManifest);
        using var changed = Client(_ => Ok(tampered));
        using var wrong = Client(_ => Ok(original));
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(key, changed).CheckAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(other, wrong).CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A feed cannot use duplicate JSON fields to change how the signed release is interpreted.</summary>
    [Fact]
    public async Task CheckRejectsDuplicateSignedFields()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var signed = Manifest().Sign(key);
        var envelope = System.Text.Json.JsonSerializer.Deserialize(signed, UpdateManifestJson.Default.SignedUpdateManifest)!;
        var payload = System.Text.Encoding.UTF8.GetString(envelope.Payload).Replace(
            "\"version\":\"1.1.0\"", "\"version\":\"1.0.0\",\"version\":\"1.1.0\"", StringComparison.Ordinal);
        var bytes = System.Text.Encoding.UTF8.GetBytes(payload);
        var signature = key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var manifest = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new SignedUpdateManifest(bytes, signature), UpdateManifestJson.Default.SignedUpdateManifest);
        using var client = Client(_ => Ok(manifest));
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(key, client).CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A valid signature cannot transfer a release between distribution targets.</summary>
    /// <param name="appId">The application ID in the signed release.</param>
    /// <param name="target">The distribution target in the signed release.</param>
    [Theory]
    [InlineData("other.app", Target)]
    [InlineData(AppId, "linux-arm64-appimage")]
    public async Task CheckRejectsASignedReleaseForAnotherAppOrDistribution(string appId, string target)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(_ => Ok((Manifest() with { AppId = appId, Target = target }).Sign(key)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(key, client).CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Machine feeds retain the original envelope and cannot use the existing Windows installer helper.</summary>
    /// <param name="target">The machine distribution target.</param>
    /// <param name="kind">Its package format.</param>
    /// <param name="legacyTarget">The existing unscoped target for the same package and architecture.</param>
    [Theory]
    [InlineData("win-x86-machine-msi", WindowsInstallerKind.Msi, "win-x86-msi")]
    [InlineData("win-x64-machine-msi", WindowsInstallerKind.Msi, "win-x64-msi")]
    [InlineData("win-arm64-machine-msi", WindowsInstallerKind.Msi, "win-arm64-msi")]
    [InlineData("win-x86-machine-exe", WindowsInstallerKind.Exe, "win-x86-exe")]
    [InlineData("win-x64-machine-exe", WindowsInstallerKind.Exe, "win-x64-exe")]
    [InlineData("win-arm64-machine-exe", WindowsInstallerKind.Exe, "win-arm64-exe")]
    public async Task MachineFeedIsBoundToItsTargetAndCannotUseTheExistingHelper(
        string target, WindowsInstallerKind kind, string legacyTarget)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        // Outer whitespace survives authentication and distinguishes the original envelope from a reserialization.
        byte[] signed = [.. "\n  "u8, .. (Manifest() with { Target = target }).Sign(key), .. "\n"u8];
        using var client = Client(uri => uri == Feed ? Ok(signed) : throw new InvalidOperationException("Unexpected artifact request."));
        var token = TestContext.Current.CancellationToken;
        var publicKey = key.ExportSubjectPublicKeyInfoPem();
        var machine = new AppUpdater(AppId, target, "1.0.0", Feed, publicKey, client);
        var legacy = new AppUpdater(AppId, legacyTarget, "1.0.0", Feed, publicKey, client);

        var release = Assert.IsType<AppUpdate>(await machine.CheckAsync(token));
        Assert.Equal(signed, release.SignedEnvelope.ToArray());
        Assert.Equal(target, UpdateManifest.Verify(release.SignedEnvelope.Span, key).Target);
        await Assert.ThrowsAsync<InvalidDataException>(() => legacy.CheckAsync(token));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => WindowsInstallerUpdate.StageAsync(release, kind, null, token));
        WindowsInstallerUpdate.RejectMachineTarget(legacyTarget);
    }

    /// <summary>Limits the size of the feed before decoding the signature envelope.</summary>
    [Fact]
    public async Task CheckCapsAnOversizedFeedWithoutTrustingContentLength()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableStream(new byte[UpdateManifest.MaximumEnvelopeBytes + 1]))
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(key, client).CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Publishes the staged file only after digest and size verification.</summary>
    [Fact]
    public async Task DownloadFollowsHttpsRedirectsAndCreatesAFileOnlyAfterVerification()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(uri => uri == Feed ? Redirect("/stable.json") :
            uri.Host == Feed.Host ? Ok(Manifest().Sign(key)) :
            uri == Artifact ? Redirect("https://cdn.example/immutable-release") : Ok(Payload));
        var updater = Create(key, client);
        var token = TestContext.Current.CancellationToken;
        var update = Assert.IsType<AppUpdate>(await updater.CheckAsync(token));
        Assert.Equal("Release notes", update.Notes);
        Assert.Equal(Payload.Length, update.Size);
        var directory = Directory.CreateTempSubdirectory("sharpite-update-test-");
        try
        {
            var destination = Path.Combine(directory.FullName, "app.AppImage");
            var progress = new DownloadProgress(received =>
            {
                Assert.Equal(Payload.Length, received);
                Assert.False(File.Exists(destination));
            });
            await updater.DownloadAsync(update, destination, progress, token);
            Assert.Equal(Payload, await File.ReadAllBytesAsync(destination, token));
            Assert.Single(directory.EnumerateFiles());
            await Assert.ThrowsAsync<IOException>(() => updater.DownloadAsync(update, destination, cancellationToken: token));
            await Assert.ThrowsAsync<ArgumentException>(() => Create(key, client).DownloadAsync(update, destination, cancellationToken: token));
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Unsafe redirect destinations are rejected before contacting the target.</summary>
    /// <param name="location">The location returned in the redirect.</param>
    [Theory]
    [InlineData("http://updates.example/latest.json")]
    [InlineData("https://user@updates.example/latest.json")]
    public async Task CheckRejectsAnUnsafeRedirectBeforeSendingARequest(string location)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(uri =>
        {
            Assert.Equal(Feed, uri);
            return Redirect(location);
        });
        await Assert.ThrowsAsync<HttpRequestException>(() => Create(key, client).CheckAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Rejects mismatched bytes, short responses and oversized responses.</summary>
    /// <param name="response">The untrusted response body.</param>
    [Theory]
    [InlineData("wrong same bytes")]
    [InlineData("short")]
    [InlineData("too long to be this release")]
    public async Task InvalidArtifactNeverAppearsAtDestination(string response)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(uri => uri == Feed ? Ok(Manifest().Sign(key)) : new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableStream(System.Text.Encoding.UTF8.GetBytes(response)))
        });
        var updater = Create(key, client);
        var token = TestContext.Current.CancellationToken;
        var update = Assert.IsType<AppUpdate>(await updater.CheckAsync(token));
        var directory = Directory.CreateTempSubdirectory("sharpite-update-test-");
        try
        {
            var destination = Path.Combine(directory.FullName, "app.AppImage");
            await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(update, destination, cancellationToken: token));
            Assert.Empty(directory.EnumerateFiles());
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Removes a canceled partial download and permits a retry.</summary>
    [Fact]
    public async Task CancellationClearsStagingAndAllowsRetry()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = Client(uri => Ok(uri == Feed ? Manifest().Sign(key) : Payload));
        var updater = Create(key, client);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var update = Assert.IsType<AppUpdate>(await updater.CheckAsync(cancellation.Token));
        var directory = Directory.CreateTempSubdirectory("sharpite-update-test-");
        try
        {
            var destination = Path.Combine(directory.FullName, "app.AppImage");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updater.DownloadAsync(update, destination,
                new DownloadProgress(_ => cancellation.Cancel()), cancellation.Token));
            Assert.Empty(directory.EnumerateFiles());
            await updater.DownloadAsync(update, destination, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(Payload, await File.ReadAllBytesAsync(destination, TestContext.Current.CancellationToken));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static UpdateManifest Manifest(string version = "1.1.0") => new(1, AppId, Target, version, Artifact.AbsoluteUri,
        Payload.Length, Convert.ToHexString(SHA256.HashData(Payload)), "Release notes");

    private static AppUpdater Create(ECDsa key, HttpClient client, string installed = "1.0.0") =>
        new(AppId, Target, installed, Feed, key.ExportSubjectPublicKeyInfoPem(), client);

    private static HttpResponseMessage Ok(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };

    private static HttpClient Client(Func<Uri, HttpResponseMessage> response) => new(new FeedHandler(response));

    private sealed class FeedHandler(Func<Uri, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(response(request.RequestUri!));
        }
    }

    private sealed class DownloadProgress(Action<long> progress) : IProgress<long>
    {
        public void Report(long value) => progress(value);
    }

    private sealed class NonSeekableStream(byte[] contents) : MemoryStream(contents)
    {
        public override bool CanSeek => false;
    }
}
