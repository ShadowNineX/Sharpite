using System.IO.Compression;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Sharpite;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the opt-in Razor export surface and document lifetime boundary.</summary>
public sealed class RazorInteropTests
{
    private sealed class Example : ComponentBase;

    private static AssetStore Frontend()
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            zip.CreateEntry("index.html");
        stream.Position = 0;
        return new AssetStore(stream, "", "Embedded", "v1", false);
    }

    /// <summary>Chromium can preload Razor scripts before reporting the main frame's navigation commit.</summary>
    [Fact]
    public async Task RazorAssetsLoadBeforeCommitAndBetweenDocuments()
    {
        var builder = SharpiteApp.CreateBuilder().UseRazor<Example>();
        await using var app = builder.Build();
        using var assets = Frontend();
        var hosts = 0;
        var window = new Window(app, 1, new WindowOptions("main"), owner =>
        {
            hosts++;
            return builder.ComponentFactory!(owner);
        }, null);
        var script = new Uri(window.BaseUri, "_framework/blazor.webview.js");
        var modules = new Uri(window.BaseUri, "_framework/blazor.modules.json");

        var preload = window.Serve(assets, script);
        Assert.Equal(200, preload.Status);
        Assert.Equal("text/javascript", preload.Mime);
        Assert.NotEmpty(preload.Bytes);
        Assert.Equal("[]"u8.ToArray(), window.Serve(assets, modules).Bytes);
        Assert.Equal(0, hosts);

        window.Committed(window.BaseUri.AbsoluteUri);
        Assert.Equal(1, hosts);
        Assert.Equal(preload.Bytes, window.Serve(assets, script).Bytes);
        window.EndDocument();
        Assert.Equal(200, window.Serve(assets, script).Status);
        Assert.Equal(1, hosts);
    }

    /// <summary>Only local, component-enabled windows can serve the embedded Razor runtime.</summary>
    [Fact]
    public async Task RazorAssetsRespectWindowBoundaries()
    {
        var builder = SharpiteApp.CreateBuilder().UseRazor<Example>();
        await using var app = builder.Build();
        using var assets = Frontend();
        var local = new Window(app, 1, new WindowOptions("main"), builder.ComponentFactory, null);
        var viewerOptions = new WindowOptions("preview");
        viewerOptions.ConfigureViewer("/", "Preview", 640, 480, false);
        var viewer = new Window(app, 2, viewerOptions, builder.ComponentFactory, null);
        var remote = new Window(app, 3, new WindowOptions("remote").Navigate("https://example.org/"), builder.ComponentFactory, null);
        var plain = new Window(app, 4, new WindowOptions("plain"), null, null);
        var script = new Uri(local.BaseUri, "_framework/blazor.webview.js");
        Assert.Equal(404, viewer.Serve(assets, script).Status);
        Assert.Equal(404, remote.Serve(assets, script).Status);
        Assert.Equal(404, plain.Serve(assets, script).Status);
        Assert.Equal(404, local.Serve(assets, new Uri("https://example.org/_framework/blazor.webview.js")).Status);
        Assert.Equal(404, local.Serve(assets, new Uri(local.BaseUri, "_framework/other.js")).Status);
    }

    /// <summary>Razor names are explicit, unique and scoped to each app builder.</summary>
    [Fact]
    public void ExportsAreExplicit()
    {
        var builder = SharpiteApp.CreateBuilder();
        Assert.Null(builder.ComponentFactory);
        Assert.Same(builder, builder.UseRazor<Example>(razor =>
        {
            Assert.Same(razor, razor.Export<Example>("first").Export<Example>("second"));
            Assert.Throws<ArgumentException>(() => razor.Export<Example>("first"));
            Assert.Throws<ArgumentException>(() => razor.Export<Example>(" "));
        }));
        Assert.NotNull(builder.ComponentFactory);
        var other = SharpiteApp.CreateBuilder();
        Assert.Same(other, other.UseRazor(razor => razor.Export<Example>("first")));
        Assert.Throws<ArgumentException>(() => other.UseRazor<Example>(" "));
        Assert.Throws<ArgumentNullException>(() => other.UseRazor(null!));
    }

    /// <summary>Registering generated metadata retains a single JS runtime per page and isolates page lifetimes.</summary>
    [Fact]
    public async Task JsonContextsPreservePageScopes()
    {
        var builder = SharpiteApp.CreateBuilder().UseRazor<Example>(razor =>
        {
            Assert.Throws<ArgumentNullException>(() => razor.AddJsonContext(null!));
            Assert.Same(razor, razor.AddJsonContext(BridgeJson.Default)
                .AddJsonContext(BridgeJson.Default).Export<Example>("example"));
        });
        await using var app = builder.Build();
        await using var first = app.Services.CreateAsyncScope();
        await using var second = app.Services.CreateAsyncScope();
        var runtime = Assert.Single(first.ServiceProvider.GetServices<IJSRuntime>());
        Assert.Same(runtime, first.ServiceProvider.GetRequiredService<IJSRuntime>());
        Assert.NotSame(runtime, second.ServiceProvider.GetRequiredService<IJSRuntime>());
    }

    /// <summary>JavaScript-only pages get a fresh renderer per local document. Origin grants never enable Razor remotely.</summary>
    [Fact]
    public async Task DynamicComponentsStayLocal()
    {
        var builder = SharpiteApp.CreateBuilder().UseRazor(razor => razor.Export<Example>("example"));
        await using var app = builder.Build();
        var hosts = new List<IComponentHost>();
        IComponentHost Create(Window window)
        {
            var host = builder.ComponentFactory!(window);
            hosts.Add(host);
            return host;
        }

        const string page = "https://example.org/";
        var remote = new Window(app, 1, new WindowOptions("remote").Navigate(page).AllowOrigin(page, "example"), Create, null);
        remote.Committed(page);
        Assert.Empty(hosts);
        var local = new Window(app, 2, new WindowOptions("local"), Create, null);
        using var assets = Frontend();
        Assert.Equal(200, local.Serve(assets, new Uri(local.BaseUri, "_framework/blazor.webview.js")).Status);
        Assert.Empty(hosts);
        local.Committed(local.BaseUri.AbsoluteUri);
        var first = Assert.Single(hosts);
        local.Committed(local.BaseUri.AbsoluteUri);
        Assert.Equal(2, hosts.Count);
        Assert.NotSame(first, hosts[1]);
        local.EndDocument();
    }

    /// <summary>Disposing an island more than once is safe, and late events cannot reach its parent.</summary>
    [Fact]
    public async Task LateCallbacksAreIgnored()
    {
        var island = new WebIsland<object, int>();
        var events = new List<int>();
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(island.OnEvent)] = EventCallback.Factory.Create<int>(events, events.Add)
        }).SetParameterProperties(island);
        await island.DispatchAsync(3);
        await island.DisposeAsync();
        await island.DisposeAsync();
        await island.DispatchAsync(4);
        Assert.Equal([3], events);
    }
}
