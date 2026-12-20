using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sharpite;
using Xunit;

namespace Sharpite.Tests;

public sealed partial class ManagedRuntimeTests
{
    /// <summary>Embedded pages can load the generated client and bridge only at the app origin.</summary>
    [Fact]
    public async Task EmbeddedWebViewServesOnlyPackagedAssetsAndItsBridge()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var view = new EmbeddedWebView(EmbeddedAssets(), services, new HashSet<Type>(), _ => { });
        Assert.Equal("text/html", view.Serve(EmbeddedWebView.Origin).Mime);
        Assert.Equal(200, view.Serve(new(EmbeddedWebView.Origin, "sharpite/bindings.js")).Status);
        var bridgeUri = new Uri(EmbeddedWebView.Origin, EmbeddedWebView.BridgePath);
        var bridge = view.Serve(bridgeUri);
        Assert.Equal("text/javascript", bridge.Mime);
        Assert.DoesNotContain("SHARPITE_MESSAGE_PORT", Encoding.UTF8.GetString(bridge.Bytes));
        Assert.False(view.CanNavigate(bridgeUri));
        Assert.Contains("frame-src 'none'", EmbeddedWebView.ContentSecurityPolicy);

        foreach (var address in new[]
        {
            "http://sharpite.localhost/", "https://sharpite.localhost:444/", "https://other.invalid/",
            "https://user@sharpite.localhost/", "file:///index.html", "https://sharpite.localhost/_sharpite/upload/ticket"
        })
        {
            var uri = new Uri(address);
            Assert.Equal(404, view.Serve(uri).Status);
            Assert.Null(view.Connect(uri, _ => { }));
        }
    }

    /// <summary>A custom WebKit origin serves only its own packaged resources and may open its own document.</summary>
    [Fact]
    public async Task EmbeddedWebViewUsesItsConfiguredOrigin()
    {
        var appOrigin = new Uri("sharpite://app/");
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var view = new EmbeddedWebView(EmbeddedAssets(), services, new HashSet<Type>(), _ => { }, appOrigin);
        Assert.Equal(200, view.Serve(new(appOrigin, "sharpite/bindings.js")).Status);
        Assert.Contains("sharpite://app", Encoding.UTF8.GetString(view.Serve(new(appOrigin, EmbeddedWebView.BridgePath)).Bytes));
        foreach (var address in new[] { EmbeddedWebView.Origin.AbsoluteUri, "sharpite://other/", "https://app/",
                     "sharpite://user@app/", "sharpite://app:8080/" })
        {
            var uri = new Uri(address);
            Assert.Equal(404, view.Serve(uri).Status);
            Assert.Null(view.Connect(uri, _ => { }));
        }
        Assert.NotNull(view.Connect(appOrigin, _ => { }));
    }

    /// <summary>The authenticated port owns one cancellable document and cannot drive its replacement.</summary>
    [Fact]
    public async Task EmbeddedWebViewRetiresDocumentAndRejectsLateMessages()
    {
        var cancellation = new CancellationProbe();
        await using var services = new ServiceCollection().AddSingleton(_ => cancellation).AddScoped<Service>()
            .BuildServiceProvider();
        var sent = new ConcurrentQueue<Envelope>();
        var dispatched = DispatchQueues.GetValue(sent, _ => new());
        await using var view = new EmbeddedWebView(EmbeddedAssets(), services, new HashSet<Type> { typeof(Service) },
            dispatched.Enqueue);
        var previous = Assert.IsType<EmbeddedWebView.Connection>(view.Connect(EmbeddedWebView.Origin, Send));
        var hello = new Envelope("hello", DocumentId: "first", Secret: view.PortMessage["sharpite:port:".Length..]);
        var read = hello with { Kind = "invoke", Name = "test.service.read", Id = 1, Data = Json("[]") };

        Receive(previous, read);
        Receive(previous, hello with { Secret = "invalid" });
        Assert.Null(view.Document);
        Receive(previous, hello);
        Assert.NotNull(view.Document);
        Assert.Null(view.Connect(EmbeddedWebView.Origin, Send));
        Receive(previous, read);
        Assert.Equal("scoped", (await Next(sent)).Data?.GetString());
        Receive(previous, hello with { Kind = "subscribe", Name = "test.event" });
        view.Document.Emit(new TestEvent("mobile"));
        Assert.Equal("test.event", (await Next(sent)).Name);
        var result = view.Document.RequestAsync(new TestRequest(1), TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);
        var request = await Next(sent);
        Receive(previous, hello with { Kind = "result", Name = request.Name, Id = request.Id, Data = Json("\"ok\"") });
        Assert.Equal("ok", await result);

        Receive(previous, read with { Name = "test.cancel", Id = 2 });
        await cancellation.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Release.Set();
        view.Disconnect();
        Assert.True(cancellation.Token.IsCancellationRequested);
        var current = Assert.IsType<EmbeddedWebView.Connection>(view.Connect(EmbeddedWebView.Origin, Send));
        Receive(previous, hello);
        Assert.Null(view.Document);
        Receive(current, hello with { DocumentId = "second" });
        Receive(previous, read with { DocumentId = "second", Id = 3 });
        Receive(current, read with { DocumentId = "second", Id = 4 });
        var reply = await Next(sent);
        Assert.Equal(4, reply.Id);
        Assert.Equal("second", reply.DocumentId);
        Assert.Equal("scoped", reply.Data?.GetString());
        Assert.Empty(sent);

        static void Receive(EmbeddedWebView.Connection connection, Envelope envelope) =>
            connection.Receive(JsonSerializer.Serialize(envelope, BridgeJson.Default.Envelope));
        void Send(string json) => sent.Enqueue(JsonSerializer.Deserialize(json, BridgeJson.Default.Envelope)!);
    }

    private static AssetStore EmbeddedAssets()
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var html = archive.CreateEntry("index.html").Open())
                html.Write("<!doctype html>"u8);
            using var bindings = archive.CreateEntry("sharpite/bindings.js").Open();
            bindings.Write("export {};"u8);
        }
        stream.Position = 0;
        return new(stream, ".", "Embedded", "", spa: true);
    }
}
