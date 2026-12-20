using System.Net;
using System.Net.Http.Headers;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Verifies HTTP request interpretation and safe webview response metadata.</summary>
public sealed class AssetMiddlewareTests
{
    /// <summary>Remote and display-only windows cannot invoke app middleware.</summary>
    [Fact]
    public void MiddlewareRequiresATrustedLocalWindow()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var local = new Window(app, 1, new WindowOptions("main"), null, null);
        var remote = new Window(app, 2, new WindowOptions("remote").Navigate("https://example.net/"), null, null);
        var options = new WindowOptions("viewer");
        options.ConfigureViewer("/viewer.html", "Viewer", 300, 200, false);
        var viewer = new Window(app, 3, options, null, null);
        Assert.True(local.AcceptsAssetMiddleware);
        Assert.False(remote.AcceptsAssetMiddleware);
        Assert.False(viewer.AcceptsAssetMiddleware);
    }

    /// <summary>A HEAD response keeps the representation length without ever serializing content.</summary>
    [Fact]
    public async Task HeadPreservesRepresentationLength()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new HeadContent() };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        var result = await AssetMiddleware.ReadResponse(response, head: true, TestContext.Current.CancellationToken);
        Assert.Empty(result.Bytes);
        Assert.Equal("text/plain", result.Mime);
        Assert.Contains("Content-Length: 17\r\n", result.Headers);
    }

    /// <summary>Malformed header values cannot inject an additional field into a native response.</summary>
    [Fact]
    public async Task RejectsHeaderLineBreaks()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        Assert.True(response.Headers.TryAddWithoutValidation("X-Test", "line\r\nOther: 1"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            AssetMiddleware.ReadResponse(response, head: false, TestContext.Current.CancellationToken));
    }

    /// <summary>Content headers and verb survive the transport along with the exact request bytes.</summary>
    [Fact]
    public async Task RequestPreservesBinaryContentAndHeaders()
    {
        using var request = AssetMiddleware.ReadRequest(new Uri("sharpite://localhost/api?arg=2"), "PATCH",
            "Content-Type:application/octet-stream\nX-Reference:part\n", [0, 255, 0, 17]);
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal("?arg=2", request.RequestUri!.Query);
        Assert.Equal("part", Assert.Single(request.Headers.GetValues("X-Reference")));
        Assert.Equal("application/octet-stream", request.Content!.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 0, 255, 0, 17 }, await request.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A large application write pauses until the browser consumes it, and canceling releases its content.</summary>
    [Fact]
    public async Task LargeProducerWriteUsesBackpressureAndDisposesOnAbort()
    {
        var content = new ProbeContent();
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var result = await AssetMiddleware.ReadResponse(response, head: false, TestContext.Current.CancellationToken);
        using var body = Assert.IsType<HttpAssetBody>(result.Body);
        Assert.Empty(result.Bytes);
        Assert.Equal(-1, body.Length);
        Assert.DoesNotContain("Content-Length", result.Headers);
        Assert.True(await content.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        body.Dispose();
        await body.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(content.Disposed);
    }

    /// <summary>A response that overruns its declared length fails without leaking excess bytes.</summary>
    [Fact]
    public async Task ProducerCannotOverrunDeclaredLength()
    {
        var content = new StreamContent(new MemoryStream([1, 2, 3]));
        content.Headers.ContentLength = 2;
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var result = await AssetMiddleware.ReadResponse(response, head: false, TestContext.Current.CancellationToken);
        using var body = Assert.IsType<HttpAssetBody>(result.Body);
        Assert.Equal(2, body.Length);
        Assert.Equal(-1, await Task.Run(() => body.Read(0, new byte[2]), TestContext.Current.CancellationToken));
        body.Dispose();
        await body.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    /// <summary>A backend that requires the complete response receives a seekable file with its actual length.</summary>
    [Fact]
    public async Task CanStageGeneratedContentInASeekableBody()
    {
        var content = new ProbeContent();
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var token = TestContext.Current.CancellationToken;
        var result = await AssetMiddleware.ReadResponse(response, head: false, token, stagingLifetime: token);
        using var body = Assert.IsType<FileAssetBody>(result.Body);
        Assert.True(content.Disposed);
        Assert.Empty(result.Bytes);
        Assert.Equal(8 * AssetBody.MaxChunk, body.Length);
        Assert.Contains($"Content-Length: {body.Length}\r\n", result.Headers);
        Assert.Equal(2, body.Read(body.Length - 2, new byte[2]));
        Assert.Equal(2, body.Read(0, new byte[2]));
    }

    private sealed class ProbeContent : HttpContent
    {
        internal TaskCompletionSource<bool> Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            var write = stream.WriteAsync(new byte[8 * AssetBody.MaxChunk], token);
            Blocked.TrySetResult(!write.IsCompleted);
            await write.ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = disposing;
            base.Dispose(disposing);
        }
    }

    private sealed class HeadContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("HEAD attempted to serialize its representation.");

        protected override bool TryComputeLength(out long length)
        {
            length = 17;
            return true;
        }
    }
}
