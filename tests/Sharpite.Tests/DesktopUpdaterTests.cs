using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Verifies the ownership and lifetime of updates requested by local documents.</summary>
public sealed class DesktopUpdaterTests
{
    /// <summary>A document can stage its own release and transfers ownership only when installation is scheduled.</summary>
    [Fact]
    public async Task InstallRequiresTheCurrentDocumentsStagedRelease()
    {
        using var feed = new Feed();
        using var first = new DesktopUpdateSession();
        using var second = new DesktopUpdateSession();
        var token = TestContext.Current.CancellationToken;
        var transaction = new Transaction();
        var restart = false;
        var prepared = new PreparedAppUpdate(transaction, "unused", () => () => restart = true);
        var attempts = 0;
        var updater = new DesktopUpdater(feed.Updater, (_, progress, _) =>
        {
            attempts++;
            progress?.Report(12);
            return Task.FromResult(prepared);
        });
        var release = Assert.IsType<DesktopUpdateRelease>(await first.CheckAsync(updater, token));
        Assert.Equal(("1.1.0", "Changes", 12L), (release.Version, release.Notes, release.Size));
        Assert.NotEqual(release.Id, (await second.CheckAsync(updater, token))?.Id);
        await Assert.ThrowsAsync<ArgumentException>(() => second.DownloadAsync(updater, release.Id, _ => { }, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.InstallAsync(release.Id, Dispatch, _ => throw new Exception(), token));

        var events = new List<DesktopUpdateProgress>();
        await first.DownloadAsync(updater, release.Id, events.Add, token);
        await first.DownloadAsync(updater, release.Id, events.Add, token);
        Assert.Equal(1, attempts);
        Assert.Equal(new(release.Id, 12, 12), Assert.Single(events));
        Assert.False(restart);
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.InstallAsync(release.Id, Dispatch,
            _ => throw new InvalidOperationException("The host is busy."), token));
        Assert.False(transaction.Disposed);
        await first.InstallAsync(release.Id, Dispatch, staged => Assert.Same(prepared, staged), token);
        await Assert.ThrowsAsync<ArgumentException>(() => first.DiscardAsync(release.Id, token));
        Assert.False(transaction.Disposed);
        prepared.CreateRestart()();
        prepared.Dispose();
        Assert.True(restart);
        Assert.True(transaction.Disposed);
    }

    /// <summary>Successful discard, cancellation and document retirement release a staged package.</summary>
    [Fact]
    public async Task DiscardAndDocumentRetirementCleanUpDownloads()
    {
        using var feed = new Feed();
        await using var app = SharpiteApp.CreateBuilder().Build();
        var document = new Document(app.Services, app.Exports, null, "update-page", _ => { }, _ => { });
        var session = document.UpdateSession = new();
        var token = TestContext.Current.CancellationToken;
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var transactions = new List<Transaction>();
        var updater = new DesktopUpdater(feed.Updater, (_, _, stagingToken) =>
        {
            var transaction = new Transaction();
            transactions.Add(transaction);
            if (stagingToken == cancelled.Token) cancelled.Cancel();
            return Task.FromResult(new PreparedAppUpdate(transaction, "unused", () => () => { }));
        });

        try
        {
            var release = Assert.IsType<DesktopUpdateRelease>(await session.CheckAsync(updater, token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.DownloadAsync(updater, release.Id, _ => { }, cancelled.Token));
            Assert.True(Assert.Single(transactions).Disposed);
            await session.DownloadAsync(updater, release.Id, _ => { }, token);
            await session.DiscardAsync(release.Id, token);
            Assert.True(transactions[1].Disposed);

            var fresh = Assert.IsType<DesktopUpdateRelease>(await session.CheckAsync(updater, token));
            await session.DownloadAsync(updater, fresh.Id, _ => { }, token);
            var replacement = Assert.IsType<DesktopUpdateRelease>(await session.CheckAsync(updater, token));
            Assert.True(transactions[2].Disposed);
            await Assert.ThrowsAsync<ArgumentException>(() => session.DownloadAsync(updater, fresh.Id, _ => { }, token));
            await session.DownloadAsync(updater, replacement.Id, _ => { }, token);
            Assert.False(transactions[3].Disposed);
        }
        finally { await document.EndAsync(); }
        Assert.True(transactions[3].Disposed);
    }

    /// <summary>Unconfigured applications report availability without creating an update session.</summary>
    [Fact]
    public async Task AvailabilityIsFalseWithoutAConfiguredFeed()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var owner = new Window(app, 1, new WindowOptions("local").AllowDesktop(DesktopAccess.UpdaterCheck), null, null);
        var document = new Document(app.Services, app.Exports, null, "local", _ => { }, _ => { }, owner: owner);
        try
        {
            var availability = Assert.IsType<Export>(owner.ResolveDesktop("desktop:updater.isAvailable", document));
            var result = await availability.Invoke(app.Services, System.Text.Json.JsonElement.Parse("[]"), TestContext.Current.CancellationToken);
            Assert.False(result.GetBoolean());
            Assert.Null(document.UpdateSession);
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>A scheduled prompt can use an authenticated result even if the feed is temporarily down.</summary>
    [Fact]
    public async Task ScheduledReleaseCanSeedTheUpdaterWindow()
    {
        var token = TestContext.Current.CancellationToken;
        using var feed = new Feed();
        var release = Assert.IsType<AppUpdate>(await feed.Updater.CheckAsync(token));
        feed.Available = false;
        using var session = new DesktopUpdateSession();
        var updater = new DesktopUpdater(feed.Updater, (_, _, _) => throw new InvalidOperationException());
        var shown = Assert.IsType<DesktopUpdateRelease>(await session.CheckAsync(updater, token, release));
        Assert.Equal(release.Version, shown.Version);
        await Assert.ThrowsAsync<HttpRequestException>(() => session.CheckAsync(updater, token));
        await session.DiscardAsync(shown.Id, token);
    }

    /// <summary>The embedded update UI is served only to its own window, and its document cannot call application exports.</summary>
    [Fact]
    public async Task UpdateWindowIsolatesItsAssetsAndBridge()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var builder = SharpiteApp.CreateBuilder().UseUpdateFeed(key.ExportSubjectPublicKeyInfoPem(),
            _ => new Uri("https://updates.example/feed"));
        await using var app = builder.Build();
        const string scheme = "sharpite-updater";
        var options = new WindowOptions("updater").NavigateResource(scheme).AllowDesktop(DesktopAccess.UpdaterCheck);
        var owner = new Window(app, 1, options, null, null);
        using var request = new HttpRequestMessage(HttpMethod.Get, app.GetResourceOrigin(scheme));
        var token = TestContext.Current.CancellationToken;
        using var denied = await SharpiteApp.UpdateWindowAsset(owner, request, token);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        options.IsUpdateWindow = true;
        using var allowed = await SharpiteApp.UpdateWindowAsset(owner, request, token);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("text/html", allowed.Content.Headers.ContentType?.MediaType);
        Assert.Contains("updater.js", await allowed.Content.ReadAsStringAsync(token), StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", Assert.Single(allowed.Headers.GetValues("Content-Security-Policy")));
        var replies = new List<Envelope>();
        var document = new Document(app.Services, app.Exports, null, "update-page", _ => { },
            json => replies.Add(JsonSerializer.Deserialize(json, BridgeJson.Default.Envelope)!), owner: owner, allowAppBindings: false);
        try
        {
            document.Receive(new("invoke", "test.conditional", 1, JsonElement.Parse("[]")));
            Assert.Equal("forbidden", Assert.Single(replies).Error);
            Assert.NotNull(owner.ResolveDesktop("desktop:updater.isAvailable", document));
            Assert.Null(owner.ResolveDesktop("desktop:updater.install", document));
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>A scheduled check period must be representable by the timer.</summary>
    [Fact]
    public void ScheduledUpdaterRejectsAnInvalidInterval()
    {
        var builder = SharpiteApp.CreateBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ScheduleUpdateChecks(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ScheduleUpdateChecks(TimeSpan.FromDays(60)));
        Assert.Same(builder, builder.ScheduleUpdateChecks(TimeSpan.FromHours(6)));
        Assert.Equal(TimeSpan.FromHours(6), builder.UpdateCheckInterval);
    }

    private static Task Dispatch(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    private sealed class Transaction : IDisposable
    {
        internal bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class Feed : HttpMessageHandler
    {
        private readonly HttpClient client;
        private readonly byte[] signed;
        internal AppUpdater Updater { get; }
        internal bool Available { get; set; } = true;

        internal Feed()
        {
            const string appId = "org.sharpite.desktop-updater";
            const string target = "linux-x64-appimage";
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            signed = new UpdateManifest(1, appId, target, "1.1.0", "https://updates.example/release.AppImage",
                12, new string('0', 64), "Changes").Sign(key);
            client = new(this, disposeHandler: false);
            Updater = new(appId, target, "1.0.0", new Uri("https://updates.example/feed"), key.ExportSubjectPublicKeyInfoPem(), client);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Available ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(signed) }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        protected override void Dispose(bool disposing)
        {
            if (disposing) client.Dispose();
            base.Dispose(disposing);
        }
    }
}
