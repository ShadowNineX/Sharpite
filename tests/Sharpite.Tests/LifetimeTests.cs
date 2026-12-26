using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sharpite;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks host ownership when navigation or startup is interrupted.</summary>
public sealed class LifetimeTests
{
    /// <summary>Host navigation preserves local and remote window boundaries and private transfer paths.</summary>
    [Fact]
    public async Task HostNavigationPreservesTheWindowOriginPolicy()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var local = new Window(app, 1, new WindowOptions("main"), null, null);
        Assert.Equal(new Uri(local.BaseUri, "/next?q=1#title").AbsoluteUri, local.NavigationTarget("/next?q=1#title"));
        foreach (var target in new[] { "//other", "/\\other", "relative", "/bad\n", "https://example.org/",
                     "/nested/.." + BinaryAssets.Prefix + "ticket", Document.UploadPrefix + "ticket" })
            Assert.Throws<ArgumentException>(() => local.Navigate(target));
        var remote = new Window(app, 2, new WindowOptions("docs").Navigate("https://example.org/"), null, null);
        Assert.Equal("https://example.net/docs", remote.NavigationTarget("https://example.net/docs"));
        foreach (var target in new[] { "/", "file:///test", "http://example.org/", "https://sharpite.localhost/",
                     "https://user@example.org/", "javascript:void(0)" })
            Assert.Throws<ArgumentException>(() => remote.Navigate(target));
    }

    /// <summary>A missing or closing owner is rejected before creating a native shell.</summary>
    [Fact]
    public async Task OwnedWindowsNeedAnExistingOwner()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("child");
        Assert.Throws<ArgumentException>(() => options.OwnedBy("child"));
        Assert.Throws<ArgumentException>(() => options.OwnedBy("  "));
        options.OwnedBy("parent");
        Window Create(WindowOptions config) => app.Create(config, _ => null, (_, _) => 1, _ => { });
        Assert.Throws<InvalidOperationException>(() => Create(options));
        var parent = Create(new("parent"));
        parent.ReleasingChildren = true;
        Assert.Throws<InvalidOperationException>(() => Create(options));
        Assert.False(app.TryGetWindow("child", out _));
        Assert.Null(Create(options.WithoutOwner()).Owner);
        Assert.Equal("parent", options.OwnerName);
    }

    /// <summary>Transparency and a custom title bar are independent per-window choices.</summary>
    [Fact]
    public void WindowChromeIsOptIn()
    {
        var window = new WindowOptions("main");
        Assert.False(window.Transparent);
        Assert.False(window.Frameless);
        Assert.Same(window, window.TransparentBackground().Borderless());
        Assert.True(window.Transparent);
        Assert.True(window.Frameless);
        window.TransparentBackground(false);
        Assert.False(window.Transparent);
        Assert.True(window.Frameless);
        Assert.False(new WindowOptions("preview").Frameless);
    }

    /// <summary>The fluent overload registers only the contract and defaults to document scope.</summary>
    [Fact]
    public async Task ExposeRegistersScopedContract()
    {
        var builder = SharpiteApp.CreateBuilder().Expose<IClock, Clock>();
        await using var app = builder.Build();
        await using var first = app.Services.CreateAsyncScope();
        await using var second = app.Services.CreateAsyncScope();
        var service = first.ServiceProvider.GetRequiredService<IClock>();
        Assert.Same(service, first.ServiceProvider.GetRequiredService<IClock>());
        Assert.NotSame(service, second.ServiceProvider.GetRequiredService<IClock>());
        Assert.Contains(typeof(IClock), app.Exports);
        Assert.DoesNotContain(typeof(Clock), app.Exports);
        Assert.Null(first.ServiceProvider.GetService<Clock>());
    }

    private interface IClock;
    private sealed class Clock : IClock;

    /// <summary>A provisional navigation must not disconnect the active component host.</summary>
    [Fact]
    public async Task OnlyCommittedDocumentsReplaceTheHost()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var hosts = new List<Renderer>();
        var window = new Window(app, 1, new WindowOptions("main"), _ =>
        {
            var host = new Renderer();
            hosts.Add(host);
            return host;
        }, null);
        var url = window.BaseUri.AbsoluteUri;
        window.Committed(url);
        var original = Assert.Single(hosts);
        Assert.True(window.CanNavigate(url + "#component"));
        Assert.True(window.CanNavigate(url + "redirect"));
        Assert.False(window.CanNavigate("about:blank"));
        Assert.False(window.CanNavigate("https://example.org/"));
        window.NavigationFailed(provisional: true);
        Assert.False(window.LoadFailed);
        Assert.False(original.Disposed);
        Assert.Single(hosts);

        window.Committed(url);
        Assert.True(original.Disposed);
        Assert.Equal(2, hosts.Count);
        Assert.False(hosts[1].Disposed);
        window.NavigationFailed(provisional: false);
        Assert.True(window.LoadFailed);
        Assert.True(hosts[1].Disposed);
    }

    /// <summary>Queued and late calls from a replaced renderer cannot reach the next page.</summary>
    [Fact]
    public async Task RetiringRendererCannotRenderOrNavigate()
    {
        var queue = new Queue<Action>();
        var delivered = new List<Envelope>();
        await using var first = new Renderer();
        await using var next = new Renderer();
        var channel = new ComponentChannel(queue.Enqueue, delivered.Add) { Host = first };
        channel.Send(first, "razor", "queued");
        channel.Host = next;
        channel.Send(first, "navigate", "late");
        channel.Send(first, "razor", "stale");
        channel.Send(next, "razor", "new page");
        while (queue.TryDequeue(out var callback)) callback();
        var message = Assert.Single(delivered);
        Assert.Equal("new page", message.Data?.GetString());
    }

    /// <summary>Render batches precede calls targeting their new elements even across a thread switch.</summary>
    [Fact]
    public async Task RendererPostsInteropAfterPendingRenderBatch()
    {
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var delivered = new List<Envelope>();
        await using var host = new Renderer();
        var channel = new ComponentChannel(queue.Enqueue, delivered.Add) { Host = host };
        await Task.Run(() => channel.Send(host, "razor", "render"), TestContext.Current.CancellationToken);
        channel.Send(host, "razor", "mount");
        Assert.Empty(delivered);
        while (queue.TryDequeue(out var callback)) callback();
        Assert.Equal(["render", "mount"], delivered.Select(item => item.Data?.GetString()));
    }

    /// <summary>A failed window must release its name and any acquired native window.</summary>
    /// <param name="created">Whether creation succeeded before the menu failed.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpeningRollsBackOnFailure(bool created)
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("preview").Menu(menu => menu.Quit());
        var closed = new List<int>();
        var attached = new List<int>();
        Assert.Throws<InvalidOperationException>(() => app.Create(options, window =>
        {
            Assert.Same(window, app.GetWindow("preview"));
            if (!created) throw new InvalidOperationException("Creation failed.");
            return () => attached.Add(window.Id);
        }, (_, _) => 0, closed.Add));
        Assert.False(app.TryGetWindow("preview", out _));
        Assert.Throws<InvalidOperationException>(() => app.GetWindow("preview"));
        if (created) Assert.Equal(1, Assert.Single(closed));
        else Assert.Empty(closed);
        Assert.Empty(attached);
        var retry = app.Create(options, window => () => attached.Add(window.Id), (_, _) => 1, closed.Add);
        Assert.Equal(retry.Id, Assert.Single(attached));
        Assert.Same(retry, app.GetWindow("preview"));
    }

    /// <summary>A retired scope fault propagates after the app has released its root provider.</summary>
    [Fact]
    public async Task FailedRetirementStillDisposesRoot()
    {
        var builder = SharpiteApp.CreateBuilder();
        builder.Services.AddSingleton<Renderer>();
        var app = builder.Build();
        var root = app.Services.GetRequiredService<Renderer>();
        var fault = new InvalidOperationException("Scoped disposal failed.");
        app.Retire(Task.FromException(fault));
        Assert.Same(fault, await Assert.ThrowsAsync<InvalidOperationException>(() => app.DisposeAsync().AsTask()));
        Assert.True(root.Disposed);
    }

    /// <summary>Development reads track the current frontend while retaining generated bindings.</summary>
    [Fact]
    public void LiveAssetsRespectPackagingRules()
    {
        var root = Directory.CreateTempSubdirectory("sharpite-reload-");
        try
        {
            void Write(string name, string content)
            {
                var path = Path.Combine(root.FullName, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
            }
            Write("index.html", "live");
            Write("old.js", "live script");
            Write("sharpite/bindings.js", "shadow");
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            {
                foreach (var name in new[] { "index.html", "old.js", "sharpite/bindings.js" })
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                    writer.Write("packaged");
                }
            }
            bytes.Position = 0;
            using var assets = new AssetStore(bytes, "", "Embedded", "v1", false, root.FullName);
            Assert.Equal("live script", Encoding.UTF8.GetString(assets.Read("old.js")!));
            File.Delete(Path.Combine(root.FullName, "old.js"));
            Assert.Null(assets.Read("old.js"));
            Write("scripts/new.js", "added");
            Assert.Equal("added", Encoding.UTF8.GetString(assets.Read("scripts/new.js")!));
            Assert.Equal("packaged", Encoding.UTF8.GetString(assets.Read("sharpite/bindings.js")!));
            foreach (var key in new[] { "node_modules/app.js", "Package.json", ".private/key.txt",
                "dist/index.html", "Component.razor", "vite.config.js", "sharpite/unlisted.js" })
            {
                Write(key, "excluded");
                Assert.Null(assets.Read(key));
            }
        }
        finally { root.Delete(true); }
    }

    private sealed class Renderer : IComponentHost
    {
        public bool Disposed { get; private set; }
        public void Receive(Uri uri, string message) { }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
