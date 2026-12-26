using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks HTTP destination policy before any network request is made.</summary>
public sealed class DesktopHttpTests
{
    /// <summary>A named proxy is selected only from the backend policy and receives the permitted request.</summary>
    [Fact]
    public async Task NamedProxyUsesTheConfiguredLocalEndpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        var options = new WindowOptions("http").AllowHttpProxy("work", proxy.AbsoluteUri);
        var rules = new[] { DesktopHttpRule.Parse("http://example.invalid/", [], allowed: true) };
        var request = new DesktopHttpRequest("http://example.invalid/path", "GET", [], false, "follow", "work", 5000, 1000);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var accept = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        await using var messages = DesktopHttp.Send(request, default, rules, stop.Token, options.HttpProxies).GetAsyncEnumerator(stop.Token);
        var read = messages.MoveNextAsync().AsTask();
        using var peer = await accept;
        using var network = peer.GetStream();
        using var reader = new StreamReader(network, Encoding.ASCII, leaveOpen: true);
        var firstLine = await reader.ReadLineAsync(stop.Token);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stop.Token))) { }
        await network.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), stop.Token);
        Assert.True(await read);
        Assert.Equal("GET http://example.invalid/path HTTP/1.1", firstLine);
        Assert.Equal(200, messages.Current.Json.GetProperty("status").GetInt32());
        Assert.False(await messages.MoveNextAsync());
    }

    /// <summary>Unknown proxy names and out-of-range deadlines fail before making a request.</summary>
    [Fact]
    public async Task UnconfiguredProxyAndInvalidTimeoutsAreRejected()
    {
        var rules = new[] { DesktopHttpRule.Parse("http://example.invalid/", [], allowed: true) };
        var request = new DesktopHttpRequest("http://example.invalid/", "GET", [], false, "follow", "missing");
        var token = TestContext.Current.CancellationToken;
        await using (var call = DesktopHttp.Send(request, default, rules, token).GetAsyncEnumerator(token))
            await Assert.ThrowsAsync<HttpScopeDeniedException>(() => call.MoveNextAsync().AsTask());
        foreach (var invalid in new[] { request with { Proxy = null, TimeoutMs = 0 }, request with { Proxy = null, TimeoutMs = 120001 },
                     request with { Proxy = null, ConnectTimeoutMs = 0 }, request with { Proxy = null, ConnectTimeoutMs = 30001 },
                     request with { Proxy = null, MaxRedirections = -1 }, request with { Proxy = null, MaxRedirections = 11 } })
        {
            await using var call = DesktopHttp.Send(invalid, default, rules, token).GetAsyncEnumerator(token);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => call.MoveNextAsync().AsTask());
        }
    }

    /// <summary>A deadline covers response headers across redirect hops without resetting.</summary>
    [Fact]
    public async Task TotalTimeoutCoversHeadersAndRedirects()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
        var rules = new[] { DesktopHttpRule.Parse(url, [], allowed: true) };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var request = new DesktopHttpRequest(url, "GET", [], false, "follow", TimeoutMs: 1500);
        var accept = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        await using var messages = DesktopHttp.Send(request, default, rules, stop.Token).GetAsyncEnumerator(stop.Token);
        var result = messages.MoveNextAsync().AsTask();
        using var first = await accept;
        using var firstStream = first.GetStream();
        using var reader = new StreamReader(firstStream, Encoding.ASCII, leaveOpen: true);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stop.Token))) { }
        await firstStream.WriteAsync("HTTP/1.1 302 Found\r\nLocation: /next\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), stop.Token);
        using var second = await listener.AcceptTcpClientAsync(stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
    }

    /// <summary>The total deadline continues after response headers and cancels stalled body reads.</summary>
    [Fact]
    public async Task TotalTimeoutCoversTheResponseBody()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
        var rules = new[] { DesktopHttpRule.Parse(url, [], allowed: true) };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var request = new DesktopHttpRequest(url, "GET", [], false, "follow", TimeoutMs: 1000);
        var accept = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        await using var messages = DesktopHttp.Send(request, default, rules, stop.Token).GetAsyncEnumerator(stop.Token);
        var head = messages.MoveNextAsync().AsTask();
        using var peer = await accept;
        using var network = peer.GetStream();
        using var reader = new StreamReader(network, Encoding.ASCII, leaveOpen: true);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stop.Token))) { }
        await network.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\n"u8.ToArray(), stop.Token);
        Assert.True(await head);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => messages.MoveNextAsync().AsTask());
    }

    /// <summary>Proxy policy cannot carry credentials, paths or ambiguous names.</summary>
    [Fact]
    public void ProxyPolicyRejectsUntrustedInputs()
    {
        var options = new WindowOptions("http");
        Assert.Throws<ArgumentException>(() => options.AllowHttpProxy("bad/name", "http://127.0.0.1:1234"));
        Assert.Throws<ArgumentException>(() => options.AllowHttpProxy("work", "http://user:pass@127.0.0.1:1234"));
        Assert.Throws<ArgumentException>(() => options.AllowHttpProxy("work", "http://127.0.0.1:1234/path"));
        options.AllowHttpProxy("work", "http://127.0.0.1:1234");
        Assert.Throws<ArgumentException>(() => options.AllowHttpProxy("work", "http://127.0.0.1:1234"));
    }
    /// <summary>A scope matches its protocol, port, path, host and HTTP method.</summary>
    /// <param name="url">A representative destination.</param>
    /// <param name="method">The request method.</param>
    /// <param name="permitted">Whether the rule covers the destination.</param>
    [Theory]
    [InlineData("https://api.example.invalid:8443/v1", "GET", true)]
    [InlineData("https://api.example.invalid:8443/v1/records?size=2", "get", true)]
    [InlineData("https://api.example.invalid:8443/v1/records", "POST", false)]
    [InlineData("http://api.example.invalid:8443/v1/records", "GET", false)]
    [InlineData("https://api.example.invalid/v1/records", "GET", false)]
    [InlineData("https://api.example.invalid:8443/v12/records", "GET", false)]
    [InlineData("https://example.invalid:8443/v1/records", "GET", false)]
    [InlineData("https://api.other.invalid:8443/v1/records", "GET", false)]
    public void DestinationsMatchEachScopeComponent(string url, string method, bool permitted)
    {
        var scope = DesktopHttpRule.Parse("https://*.example.invalid:8443/v1/", ["GET"], allowed: true);
        var uri = DesktopHttpRule.ParseDestination(url);
        Assert.Equal(permitted, scope.Matches(uri, DesktopHttpRule.NormalPath(uri), method));
    }

    /// <summary>An explicit exclusion wins even when an allow rule matches the same request.</summary>
    [Fact]
    public async Task DeniedDestinationNeverStartsAnHttpRequest()
    {
        var rules = new[]
        {
            DesktopHttpRule.Parse("https://api.example.invalid/", [], allowed: true),
            DesktopHttpRule.Parse("https://api.example.invalid/internal/", [], allowed: false)
        };
        var request = new DesktopHttpRequest("https://api.example.invalid/internal/report", "GET", [], false, "follow");
        var token = TestContext.Current.CancellationToken;
        await using var messages = DesktopHttp.Send(request, default, rules, token).GetAsyncEnumerator(token);
        await Assert.ThrowsAsync<HttpScopeDeniedException>(() => messages.MoveNextAsync().AsTask());
    }

    /// <summary>A transfer needs local filesystem, HTTP and direction grants.</summary>
    /// <param name="http">Whether the page has an HTTP scope.</param>
    /// <param name="file">Whether the page has a filesystem scope.</param>
    /// <param name="transfer">The explicit direction grant.</param>
    /// <param name="upload">Whether uploads are exposed.</param>
    /// <param name="download">Whether downloads are exposed.</param>
    [Theory]
    [InlineData(true, true, FileTransferAccess.None, false, false)]
    [InlineData(true, false, FileTransferAccess.Upload, false, false)]
    [InlineData(false, true, FileTransferAccess.Download, false, false)]
    [InlineData(true, true, FileTransferAccess.Upload, true, false)]
    [InlineData(true, true, FileTransferAccess.Download, false, true)]
    public async Task TransferRoutesRequireIndependentGrants(bool http, bool file, FileTransferAccess transfer,
        bool upload, bool download)
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("transfer");
        if (http) options.AllowHttp("https://api.example.invalid/");
        if (file) options.AllowFileRoot("work", FileRootAccess.ReadWrite);
        if (transfer != FileTransferAccess.None) options.AllowFileTransfers(transfer);
        var window = new Window(app, 1, options, null, null);
        var document = new Document(app.Services, app.Exports, null, "local", _ => { }, _ => { }, owner: window);
        try
        {
            Assert.Equal(upload, window.ResolveDesktop(DesktopMethod.Prefix + DesktopMethod.FileUpload, document) is not null);
            Assert.Equal(download, window.ResolveDesktop(DesktopMethod.Prefix + DesktopMethod.FileDownload, document) is not null);
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>Scopes accept HTTP destinations without user credentials or query rules.</summary>
    /// <param name="url">The invalid scope expression.</param>
    [Theory]
    [InlineData("file:///local/data")]
    [InlineData("https://api.example.invalid/items?page=1")]
    [InlineData("https://api.example.invalid/#section")]
    public void RejectsUnsupportedScopes(string url) => Assert.Throws<ArgumentException>(() => DesktopHttpRule.Parse(url, [], allowed: true));
}
