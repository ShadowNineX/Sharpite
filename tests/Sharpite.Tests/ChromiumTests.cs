using System.Text;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Backend selection, origin boundaries and the private browser transport.</summary>
public sealed class ChromiumTests
{
    /// <summary>A helper must leave the message loop before it can use the bounded cleanup allowance.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ShutdownWaitsForAcknowledgedCleanupOnlyOnce(bool immediateExit, bool cleanupExit)
    {
        var shutdown = new ChromiumShutdown();
        var waits = new List<int>();
        var exited = shutdown.WaitForExit(milliseconds =>
        {
            waits.Add(milliseconds);
            shutdown.Observe(new(BrowserCommand.Finalizing, 0, 0, "", []));
            return waits.Count == 1 ? immediateExit : cleanupExit;
        });
        Assert.Equal(immediateExit || cleanupExit, exited);
        Assert.Equal(immediateExit ? new[] { 5000 } : [5000, 10000], waits);
    }

    /// <summary>Missing, unrelated or malformed signals cannot extend the helper deadline.</summary>
    [Fact]
    public void UnresponsiveHelperGetsNoCleanupAllowance()
    {
        var shutdown = new ChromiumShutdown();
        shutdown.Observe(new(BrowserCommand.Close, 1, 0, "", []));
        shutdown.Observe(new(BrowserCommand.Finalizing, 1, 0, "", []));
        shutdown.Observe(new(BrowserCommand.Finalizing, 0, 1, "", []));
        shutdown.Observe(new(BrowserCommand.Finalizing, 0, 0, "invalid", []));
        shutdown.Observe(new(BrowserCommand.Finalizing, 0, 0, "", [1]));
        var waits = new List<int>();
        Assert.False(shutdown.WaitForExit(ms => { waits.Add(ms); return false; }));
        Assert.Equal([5000], waits);
    }

    /// <summary>System applications never require CEF. Selecting Chromium alone does not start a helper.</summary>
    [Fact]
    public void BackendSelectionIsPerApplication()
    {
        var builder = SharpiteApp.CreateBuilder();
        using var system = builder.Build();
        Assert.Equal(WebViewBackend.System, system.Backend);
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.UseBackend((WebViewBackend)99));
        var other = SharpiteApp.CreateBuilder();
        Assert.Same(other, other.UseBackend(WebViewBackend.Chromium));
        using var app = other.Build();
        Assert.Equal(WebViewBackend.Chromium, app.Backend);
        Assert.Null(app.Chromium);
        var info = JsonSerializer.SerializeToElement(app.Info, DesktopJson.Default.AppInfo);
        Assert.Equal("Chromium", info.GetProperty("backend").GetString());
        Assert.Equal(WebViewBackend.System, system.Info.Backend);
        Assert.Equal(WebViewBackend.System, system.Backend);
    }

    /// <summary>Local content is pinned to the reserved HTTPS origin or the current Vite port.</summary>
    [Fact]
    public void NavigationStaysWithinTheSelectedOrigin()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var local = new Window(app, 1, new WindowOptions("main"), null, null);
        Assert.True(local.CanNavigate("https://sharpite.localhost/page"));
        Assert.False(local.CanNavigate("https://sharpite.localhost.evil.example/"));
        Assert.False(local.CanNavigate("https://sharpite.localhost:1234/"));
        Assert.False(local.CanNavigate("about:blank"));
        var vite = new Window(app, 2, new WindowOptions("vite"), null, new Uri("http://127.0.0.1:5112"));
        Assert.True(vite.CanNavigate("http://127.0.0.1:5112/index.html"));
        Assert.False(vite.CanNavigate("http://127.0.0.1:5113/"));
        var remote = new Window(app, 3, new WindowOptions("remote").Navigate("https://example.org/"), null, null);
        Assert.False(remote.CanNavigate("https://sharpite.localhost/"));
        Assert.False(remote.CanNavigate("http://example.org/"));
    }

    /// <summary>AOT-safe browser configuration preserves native handles and the exact origin list.</summary>
    [Fact]
    public void BrowserConfigurationPreservesHandles()
    {
        var options = new ChromiumWindow("18446744073709551615", 800, 640, "https://example.net/",
            "profile", true, ["https://example.net"], AssetMiddleware: true,
            ResourceOrigins: ["https://widgets.sharpite-resource.localhost/"]);
        var json = JsonSerializer.SerializeToElement(options, ChromiumJson.Default.ChromiumWindow);
        Assert.Equal(options.Parent, json.GetProperty("parent").GetString());
        Assert.Equal(options.Origins[0], json.GetProperty("origins")[0].GetString());
        Assert.True(json.GetProperty("remote").GetBoolean());
        Assert.True(json.GetProperty("assetMiddleware").GetBoolean());
        Assert.Equal("https://widgets.sharpite-resource.localhost/", json.GetProperty("resourceOrigins")[0].GetString());
    }

    /// <summary>UTF-8, binary resources and request tickets survive consecutive packets.</summary>
    [Fact]
    public void PacketsAreBinarySafe()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        using var reader = new BinaryReader(stream);
        var packet = new BrowserPacket(BrowserCommand.Asset, 9, 17, "ÅÄÖ 日本語", [0, 10, 13, 26, 255]);
        packet.Write(writer);
        (packet with { WindowId = 3, Number = 19, Data = [] }).Write(writer);
        new BrowserPacket(BrowserCommand.DocumentTitleChanged, 3, 0, "窓 📄", []).Write(writer);
        stream.Position = 0;
        var first = BrowserPacket.Read(reader);
        Assert.Equal(101, (int)first.Command);
        Assert.Equal(packet.Text, first.Text);
        Assert.Equal(packet.Data, first.Data);
        Assert.Equal(17, first.Number);
        var next = BrowserPacket.Read(reader);
        Assert.Equal(3, next.WindowId);
        Assert.Equal(19, next.Number);
        Assert.Empty(next.Data);
        var title = BrowserPacket.Read(reader);
        Assert.Equal(30, (int)title.Command);
        Assert.Equal(3, title.WindowId);
        Assert.Equal("窓 📄", title.Text);
        Assert.Empty(title.Data);
        Assert.Throws<EndOfStreamException>(() => BrowserPacket.Read(reader));
    }

    /// <summary>Reject invalid framing before consuming or allocating payloads.</summary>
    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    [InlineData(BrowserPacket.MaxText + 1, 0)]
    [InlineData(0, BrowserPacket.MaxAsset + 1)]
    public void RejectsInvalidLengths(int first, int second)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        using var reader = new BinaryReader(stream);
        foreach (var field in new[] { 101, 2, 1, first, second }) writer.Write(field);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => BrowserPacket.Read(reader));
    }

    /// <summary>Title notifications carry title text with no request ticket or binary payload.</summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void RejectsUnexpectedDocumentTitleFields(int number, int dataLength)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        using var reader = new BinaryReader(stream);
        foreach (var field in new[] { 30, 2, number, 0, dataLength }) writer.Write(field);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => BrowserPacket.Read(reader));
    }

    /// <summary>A throwing app callback must not stop Chromium's transport or swallow protocol faults.</summary>
    [Fact]
    public async Task CallbackFailureLeavesTheNextBrowserEventDeliverable()
    {
        await using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var window = app.Create(new WindowOptions("preview"), _ => null, (_, _) => 1, _ => { });
        var errors = new List<AppError>();
        app.Error += errors.Add;
        var calls = 0;
        app.WindowReady += _ =>
        {
            if (++calls == 1) throw new InvalidOperationException("Failed ready callback");
        };
        var ready = new BrowserPacket(BrowserCommand.Ready, window.Id, 0, window.BaseUri.AbsoluteUri, []);
        app.HandleBrowserPacket(ready with { Command = BrowserCommand.Committed });
        app.HandleBrowserPacket(ready);
        app.HandleBrowserPacket(ready);
        Assert.Equal(2, calls);
        var error = Assert.Single(errors);
        Assert.Equal("callback 3", error.Source);
        Assert.Equal("preview", error.WindowName);
        Assert.IsType<InvalidOperationException>(error.Exception);
        Assert.Throws<InvalidDataException>(() =>
            app.HandleBrowserPacket(ready with { Command = BrowserCommand.Fatal, Text = "Transport failed" }));
    }

    /// <summary>The limit counts encoded bytes and a rejected write cannot corrupt a later message.</summary>
    [Fact]
    public void RejectsOversizedUtf8BeforeWritingHeader()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        var packet = new BrowserPacket(BrowserCommand.Send, 1, 0, new string('界', BrowserPacket.MaxText / 3 + 1), []);
        Assert.Throws<InvalidDataException>(() => packet.Write(writer));
        Assert.Equal(0, stream.Length);
        (packet with { Text = "ok" }).Write(writer);
        Assert.Equal(22, stream.Length);
    }
}
