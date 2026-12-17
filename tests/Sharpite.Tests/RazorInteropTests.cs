using Microsoft.AspNetCore.Components;
using Sharpite;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the opt-in Razor export surface and document lifetime boundary.</summary>
public sealed class RazorInteropTests
{
    private sealed class Example : ComponentBase;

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
        local.Committed(local.BaseUri.AbsoluteUri);
        var first = Assert.Single(hosts);
        Assert.NotEmpty(first.ReadAsset("/_framework/blazor.webview.js")!);
        Assert.Null(first.ReadAsset("/other.js"));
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
