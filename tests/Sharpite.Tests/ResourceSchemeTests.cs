using System.Net;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the app origin policy for registered resource handlers.</summary>
public sealed class ResourceSchemeTests
{
    /// <summary>One resource name maps to a reserved HTTPS host or a native WebKit scheme.</summary>
    [Fact]
    public void ResourceNamesStayWithinTheirMappedOrigin()
    {
        var https = ResourceScheme.Origin("notes", https: true);
        var webkit = ResourceScheme.Origin("notes", https: false);
        Assert.Equal("https://notes.sharpite-resource.localhost/", https.AbsoluteUri);
        Assert.Equal("sharpite-res-notes://localhost/", webkit.AbsoluteUri);
        Assert.Equal("notes", ResourceScheme.Name(https, https: true));
        Assert.Equal("notes", ResourceScheme.Name(webkit, https: false));
        Assert.Null(ResourceScheme.Name(new Uri("https://notes.sharpite-resource.localhost:8000"), https: true));
        Assert.Null(ResourceScheme.Name(new Uri("sharpite-res-notes://other-host/"), https: false));
        Assert.Throws<ArgumentException>(() => WebOrigin.Parse(https.AbsoluteUri));
    }

    /// <summary>Registration rejects invalid or duplicate names and freezes the app's origin list.</summary>
    [Fact]
    public void AppTakesASnapshotOfRegisteredSchemes()
    {
        var builder = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium)
            .RegisterResourceScheme("notes", Unused);
        Assert.Throws<ArgumentException>(() => builder.RegisterResourceScheme("notes", Unused));
        Assert.Throws<ArgumentException>(() => builder.RegisterResourceScheme("notes.evil", Unused));
        Assert.Throws<ArgumentException>(() => builder.RegisterResourceScheme("notes-", Unused));
        using var app = builder.Build();
        builder.RegisterResourceScheme("other", Unused);
        var options = new WindowOptions("note").NavigateResource("notes", "/open");
        var window = new Window(app, 1, options, null, new Uri("http://127.0.0.1:49152"));
        Assert.True(window.CanNavigate("https://notes.sharpite-resource.localhost/open"));
        Assert.False(window.CanNavigate("https://other.sharpite-resource.localhost/open"));
        Assert.False(window.CanNavigate("http://127.0.0.1:49152/"));
        Assert.Throws<ArgumentException>(() => app.GetResourceOrigin("other"));
    }

    /// <summary>A foreign origin is rejected before the app handler runs.</summary>
    [Fact]
    public async Task ForeignOriginCannotReachHandler()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("notes"), null, new Uri("http://127.0.0.1:49152"));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("sharpite-res-notes://localhost/file"));
        request.Headers.TryAddWithoutValidation("Origin", "http://127.0.0.1:49153");
        var result = await ResourceScheme.HandleRequest(window, request, Unused, TestContext.Current.CancellationToken);
        Assert.Equal(403, result.Status);
        Assert.DoesNotContain("Access-Control-Allow-Origin", result.Headers);
    }

    /// <summary>A preflight is answered for the exact development origin without dispatching the handler.</summary>
    [Fact]
    public async Task PreflightAllowsTheRequestedMethodAndHeaders()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("notes"), null, new Uri("http://127.0.0.1:49152"));
        using var request = new HttpRequestMessage(HttpMethod.Options, new Uri("sharpite-res-notes://localhost/file"));
        request.Headers.TryAddWithoutValidation("Origin", "http://127.0.0.1:49152");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "PATCH");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "x-test, content-type");
        var result = await ResourceScheme.HandleRequest(window, request, Unused, TestContext.Current.CancellationToken);
        Assert.Equal(204, result.Status);
        Assert.Contains("Access-Control-Allow-Origin: http://127.0.0.1:49152\r\n", result.Headers);
        Assert.Contains("Access-Control-Allow-Methods: PATCH\r\n", result.Headers);
        Assert.Contains("Access-Control-Allow-Headers: x-test, content-type\r\n", result.Headers);
    }

    /// <summary>Handler headers cannot loosen the resource origin's browser CORS policy.</summary>
    [Fact]
    public async Task ResourceOriginOwnsCorsResponseHeaders()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("notes"), null, new Uri("http://127.0.0.1:49152"));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("sharpite-res-notes://localhost/file"));
        request.Headers.TryAddWithoutValidation("Origin", "http://127.0.0.1:49152");
        var result = await ResourceScheme.HandleRequest(window, request, (_, _, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("note") };
            response.Headers.TryAddWithoutValidation("Access-Control-Allow-Origin", "*");
            response.Headers.Add("X-Revision", "fixture");
            return ValueTask.FromResult(response);
        }, TestContext.Current.CancellationToken);
        Assert.Contains("Access-Control-Allow-Origin: http://127.0.0.1:49152\r\n", result.Headers);
        Assert.DoesNotContain("Access-Control-Allow-Origin: *", result.Headers);
        Assert.Contains("X-Revision: fixture\r\n", result.Headers);
    }

    private static ValueTask<HttpResponseMessage> Unused(Window window, HttpRequestMessage request, CancellationToken token) =>
        throw new InvalidOperationException("The resource handler should not run in this test.");
}
