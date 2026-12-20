using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Sharpite;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the managed host without starting a native UI.</summary>
public sealed partial class ManagedRuntimeTests
{
    private sealed class MissingFiles(string[] files) : JsException<string[]>("missing", "Pick another file.", files)
    {
        public override string Message => "Internal diagnostics must stay on the host.";
    }
    private sealed class Unreadable() : JsException<JsonElement>("bad_data", "Cannot read.", default);

    static ManagedRuntimeTests()
    {
        GeneratedBindings.Method("test.service.read", typeof(Service), false, (sp, args, ct) => ValueTask.FromResult(JsonSerializer.SerializeToElement(sp.GetRequiredService<Service>().Value)));
        GeneratedBindings.Method("test.explicit", null, true, (sp, args, ct) => ValueTask.FromResult(JsonSerializer.SerializeToElement("explicit")));
        GeneratedBindings.Method("test.scope", typeof(DisposableService), false, (sp, args, ct) => { _ = sp.GetRequiredService<DisposableService>(); return ValueTask.FromResult(Json("null")); });
        GeneratedBindings.Method("test.cancel", null, true, (sp, _, token) => sp.GetRequiredService<CancellationProbe>().RunAsync(token));
        foreach (var name in new[] { "test.declared", "test.private" })
            GeneratedBindings.Method(name, null, true, (_, _, _) => throw new MissingFiles(["one.zip"]));
        GeneratedBindings.Error<MissingFiles, string[]>("test.declared", "MissingFiles", Info<string[]>());
        GeneratedBindings.Method("test.unreadable", null, true, (_, _, _) => throw new Unreadable());
        GeneratedBindings.Error<Unreadable, JsonElement>("test.unreadable", "Unreadable", Info<JsonElement>());
        RegisterConditionalBinding();
        RegisterStreamBinding();
        RegisterBinaryBindings();
        GeneratedBindings.Event<TestEvent>("test.event", Info<TestEvent>());
        GeneratedBindings.Request<TestRequest, string>("test.request", Info<TestRequest>(), Info<string>());
    }
    static JsonElement Json(string value) => JsonDocument.Parse(value).RootElement.Clone();
    static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() }.GetTypeInfo(typeof(T));
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ConcurrentQueue<Envelope>, ConcurrentQueue<Action>> DispatchQueues = new();
    static async Task<Envelope> Next(ConcurrentQueue<Envelope> queue)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Envelope? result;
        while (!queue.TryDequeue(out result))
        {
            while (DispatchQueues.GetValue(queue, _ => new()).TryDequeue(out var action)) action();
            if (queue.IsEmpty) await Task.Delay(10, timeout.Token);
        }
        return result;
    }
    static (Document Doc, ConcurrentQueue<Envelope> Sent) Create(IServiceProvider services, IReadOnlySet<Type> exposed,
        IReadOnlySet<string>? grants = null, TimeProvider? clock = null, bool useBinaryAssets = false, bool useBinaryUploads = false)
    {
        var sent = new ConcurrentQueue<Envelope>();
        var actions = DispatchQueues.GetValue(sent, _ => new());
        return (new Document(services, exposed, grants, "doc-1", action => actions.Enqueue(action),
            json => sent.Enqueue(JsonSerializer.Deserialize(json, BridgeJson.Default.Envelope)!), clock,
            useBinaryAssets: useBinaryAssets, useBinaryUploads: useBinaryUploads), sent);
    }
    /// <summary>Only a method's own declared errors can carry public details to its caller.</summary>
    [Fact]
    public async Task DeclaredErrorsAreScopedAndAlwaysSettle()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>());
        try
        {
            doc.Receive(new("invoke", "test.declared", 1, Json("[]")));
            var reply = await Next(sent);
            Assert.Equal("binding_error", reply.Error);
            var data = reply.Data!.Value;
            Assert.Equal("MissingFiles", data.GetProperty("type").GetString());
            Assert.Equal("missing", data.GetProperty("code").GetString());
            Assert.Equal("Pick another file.", data.GetProperty("message").GetString());
            Assert.Equal("one.zip", data.GetProperty("details")[0].GetString());
            Assert.Equal(4, data.EnumerateObject().Count());
            foreach (var name in new[] { "test.private", "test.unreadable" })
            {
                doc.Receive(new("invoke", name, 2, Json("[]")));
                var failure = await Next(sent);
                Assert.Equal("call_failed", failure.Error);
                Assert.Null(failure.Data);
            }
        }
        finally { await doc.EndAsync(); }
    }

    /// <summary>Checks explicit exports, DI exposure and per-origin grants.</summary>
    [Fact]
    public async Task ExportsAndPermissions()
    {
        var services = new ServiceCollection().AddScoped<Service>().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>());
        doc.Receive(new("invoke", "test.service.read", 1, Json("[]")));
        Assert.True((await Next(sent)).Error == "invalid_call", "DI registration alone must not export a service");
        doc.Receive(new("invoke", "test.explicit", 2, Json("[]")));
        Assert.True((await Next(sent)).Data?.GetString() == "explicit", "explicit function should be callable");
        await doc.EndAsync();
        var (allowed, replies) = Create(services, new HashSet<Type> { typeof(Service) }, new HashSet<string> { "test.service.read" });
        allowed.Receive(new("invoke", "test.explicit", 3, Json("[]")));
        Assert.True((await Next(replies)).Error == "forbidden", "remote grants must reject explicit methods too");
        allowed.Receive(new("invoke", "test.service.read", 4, Json("[]")));
        Assert.True((await Next(replies)).Data?.GetString() == "scoped", "exposed and granted service should work");
        await allowed.EndAsync();
        await services.DisposeAsync();
    }
    /// <summary>Checks subscriptions, grants and correlated requests.</summary>
    [Fact]
    public async Task EventsAndRequests()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var (first, a) = Create(services, new HashSet<Type>());
        var (second, b) = Create(services, new HashSet<Type>(), new HashSet<string>());
        first.Receive(new("subscribe", "test.event"));
        second.Receive(new("subscribe", "test.event"));
        first.Emit(new TestEvent("one")); second.Emit(new TestEvent("two"));
        Assert.True((await Next(a)).Kind == "event" && b.IsEmpty, "events must respect subscriptions and grants independently");
        first.Receive(new("unsubscribe", "test.event")); first.Emit(new TestEvent("three"));
        Assert.True(a.IsEmpty, "unsubscribed document received event");
        var r1 = first.RequestAsync(new TestRequest(1), TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var r2 = first.RequestAsync(new TestRequest(2), TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var e1 = await Next(a); var e2 = await Next(a);
        first.Receive(new("result", "wrong.name", e1.Id, Json("\"wrong\"")));
        first.Receive(new("result", "test.request", e2.Id, Json("\"second\"")));
        first.Receive(new("result", "test.request", e1.Id, Json("\"first\"")));
        Assert.True(await r1 == "first" && await r2 == "second", "out-of-order responses must match id and name");
        using var cancel = new CancellationTokenSource();
        var cancelled = first.RequestAsync(new TestRequest(3), TimeSpan.FromSeconds(5), cancel.Token); await Next(a); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        var timed = first.RequestAsync(new TestRequest(4), TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken); await Next(a);
        await Assert.ThrowsAsync<TimeoutException>(() => timed);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => second.RequestAsync(new TestRequest(5), TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        await first.EndAsync(); await second.EndAsync();
    }
    /// <summary>An invalid deadline must not start a frontend handler with side effects.</summary>
    [Fact]
    public async Task InvalidDeadlineDoesNotSend()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>());
        var token = TestContext.Current.CancellationToken;
        var request = new TestRequest(1);
        foreach (var timeout in new[] { TimeSpan.FromMilliseconds(-2), TimeSpan.MaxValue })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => doc.RequestAsync(request, timeout, token));
        await Assert.ThrowsAsync<TimeoutException>(() => doc.RequestAsync(request, TimeSpan.Zero, token));
        Assert.Empty(sent);
        await doc.EndAsync();
    }

    /// <summary>Checks that retiring a document cancels work and disposes its scope.</summary>
    [Fact]
    public async Task DocumentRetirement()
    {
        var services = new ServiceCollection().AddScoped<DisposableService>().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type> { typeof(DisposableService) });
        doc.Receive(new("invoke", "test.scope", 10, Json("[]"))); await Next(sent);
        var request = doc.RequestAsync(new TestRequest(9), TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); var message = await Next(sent);
        await doc.EndAsync();
        Assert.True(DisposableService.Disposed, "document scope was not disposed");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        doc.Receive(new("result", "test.request", message.Id, Json("\"late\"")));
        doc.Emit(new TestEvent("late")); Assert.True(sent.IsEmpty, "retired document sent a stale message");
        await services.DisposeAsync();
    }
    /// <summary>Retirement waits for a running cancellation callback before disposing its scope.</summary>
    /// <param name="deadline">Whether to expire the deadline instead of sending cancellation.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetirementWaitsForCancellationCallbacks(bool deadline)
    {
        var probe = new CancellationProbe();
        var clock = new ManualDeadline();
        await using var services = new ServiceCollection().AddScoped(_ => probe).BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>(), clock: clock);
        var token = TestContext.Current.CancellationToken;
        doc.Receive(new("invoke", "test.cancel", 10, Json("[]")));
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        doc.Receive(new("cancel", "test.explicit", 10));
        Assert.False(probe.Token.IsCancellationRequested);
        if (deadline) clock.Expire();
        else doc.Receive(new("cancel", "test.cancel", 10));
        try
        {
            Assert.Equal("cancelled", (await Next(sent)).Error);
            var retirement = doc.EndAsync();
            Assert.False(retirement.IsCompleted);
            Assert.False(probe.Disposed);
            probe.Release.Set();
            await retirement.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.True(probe.Disposed);
        }
        finally { probe.Release.Set(); }
    }

    /// <summary>Checks embedded and external asset delivery and validation.</summary>
    [Fact]
    public Task AssetDelivery()
    {
        using var zipBytes = new MemoryStream();
        using (var zip = new ZipArchive(zipBytes, ZipArchiveMode.Create, true))
        { foreach (var (name, text) in new[] { ("index.html", "shell"), ("dir/index.html", "nested"), ("app.js", "script") }) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(text); } }
        zipBytes.Position = 0;
        using var assets = new AssetStore(zipBytes, "", "Embedded", "v1", true);
        Asset Get(string p) => assets.Serve(new Uri("https://sharpite.localhost/" + p));
        Assert.True(Encoding.UTF8.GetString(Get("").Bytes) == "shell", "root index missing");
        Assert.True(Get("app.js?x=1").Mime == "text/javascript", "query must not affect asset lookup");
        Assert.True(Encoding.UTF8.GetString(Get("dir/").Bytes) == "nested", "directory index missing");
        Assert.True(Encoding.UTF8.GetString(Get("route").Bytes) == "shell", "SPA fallback missing");
        Assert.True(Get("missing.js").Status == 404 && Get("%2e%2e%2fsecret").Status == 404, "missing scripts and traversal must be rejected");
        var root = Path.Combine(Path.GetTempPath(), "sharpite-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "frontend"); Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "index.html"), "external");
            File.WriteAllText(Path.Combine(dir, AssetStore.IndexFile), "v1\nindex.html\n");
            using var external = new AssetStore(null, root, "External", "v1", false);
            Assert.True(Encoding.UTF8.GetString(external.Read("index.html")!) == "external", "external asset not served");
            Assert.True(external.Read("../index.html") is null, "external traversal accepted");
            Assert.Throws<InvalidDataException>(() => new AssetStore(null, root, "External", "v2", false));
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }
    /// <summary>Permissions apply to one exact origin in one window.</summary>
    [Fact]
    public void PermissionGrantsStayInTheirWindow()
    {
        var window = new WindowOptions("first").AllowOrigin("https://EXAMPLE.org:443", "theme.read");
        var other = new WindowOptions("second");
        Assert.Contains("theme.read", window.Grants[WebOrigin.Key(new Uri("https://example.org/settings"))]);
        Assert.Empty(other.Grants);
        Assert.DoesNotContain(WebOrigin.Key(new Uri("https://example.org:8443")), window.Grants.Keys);
        Assert.DoesNotContain(WebOrigin.Key(new Uri("https://sub.example.org")), window.Grants.Keys);
        Assert.Equal("https://[::1]:8443", WebOrigin.Key(new Uri("https://[::1]:8443/settings")));
        Assert.Equal("https://xn--bcher-kva.example", WebOrigin.Key(new Uri("https://bücher.example")));
    }

    /// <summary>Rejects unsafe or ambiguous permission origins.</summary>
    /// <param name="origin">Untrusted origin.</param>
    [Theory]
    [InlineData("http://example.org")]
    [InlineData("https://example.org/path")]
    [InlineData("https://example.org/?query")]
    [InlineData("https://example.org/#fragment")]
    [InlineData("https://user@example.org")]
    [InlineData("https://sharpite.localhost")]
    public void InvalidOriginsAreRejected(string origin)
    {
        Assert.Throws<ArgumentException>(() => new WindowOptions("first").AllowOrigin(origin, "theme.read"));
    }

    /// <summary>Checks that a configured tray menu replaces the defaults.</summary>
    [Fact]
    public Task MenuReplacement()
    {
        var options = new TrayOptions(); options.Menu(menu => menu.Item("Only", () => { }));
        Assert.True(options.Items.Labels == "Only", "custom menu must replace defaults");
        options.Menu(menu => { }); Assert.True(options.Items.Labels == "", "empty menu must remove defaults");
        return Task.CompletedTask;
    }
    /// <summary>Rejects malformed external asset paths.</summary>
    /// <param name="path">Untrusted asset key.</param>
    [Theory]
    [InlineData("../index.html")]
    [InlineData("dir/../index.html")]
    [InlineData("dir\\index.html")]
    [InlineData("/index.html")]
    public void InvalidAssetPathsAreRejected(string path)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        { using var writer = new StreamWriter(zip.CreateEntry("index.html").Open()); writer.Write("ok"); }
        bytes.Position = 0;
        using var assets = new AssetStore(bytes, "", "Embedded", "v1", false);
        Assert.Null(assets.Read(path));
    }
}
sealed class Service { public string Value => "scoped"; }
sealed class DisposableService : IDisposable { public static bool Disposed; public void Dispose() => Disposed = true; }
sealed class ManualDeadline : TimeProvider
{
    public Action Expire { get; private set; } = null!;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Assert.Equal(TimeSpan.FromSeconds(30), dueTime);
        Expire = () => callback(state);
        return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }
}
sealed class CancellationProbe : IDisposable
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ManualResetEventSlim Release { get; } = new();
    public CancellationToken Token { get; private set; }
    public bool Disposed { get; private set; }

    public async ValueTask<JsonElement> RunAsync(CancellationToken token)
    {
        Token = token;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() =>
        {
            cancelled.TrySetCanceled(token);
            Release.Wait(TimeSpan.FromSeconds(10));
        });
        Started.SetResult();
        await cancelled.Task;
        return default;
    }
    public void Dispose() => Disposed = true;
}
sealed record TestEvent(string Value) : IEvent;
sealed record TestRequest(int Value) : IRequest<string>;
