using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks HTTP destination policy before any network request is made.</summary>
public sealed class DesktopHttpTests
{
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
