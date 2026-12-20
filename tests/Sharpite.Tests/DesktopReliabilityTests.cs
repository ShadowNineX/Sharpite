using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the desktop event loop's managed boundaries without a graphical session.</summary>
public sealed class DesktopReliabilityTests
{
    // Native callback values from native/include/sharpite.hpp.
    private const int Navigating = 2, Ready = 3, Closing = 5, Closed = 6, Committed = 11,
        RendererLost = 19, OpenUrl = 21;

    private static Window Open(SharpiteApp app, string name) =>
        app.Create(new WindowOptions(name), _ => null, (_, _) => 1, _ => { });

    /// <summary>Rejects helpers missing navigation restrictions or Windows detach acknowledgements.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("sharpite-browser/1")]
    [InlineData("sharpite-browser/3")]
    public void RejectsIncompatibleChromiumHelper(string protocol)
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var error = Assert.Throws<InvalidDataException>(() =>
            app.HandleBrowserPacket(new(BrowserCommand.Open, 1, 0, protocol, [])));
        Assert.Contains("same version", error.Message);
    }

    /// <summary>A veto preserves the window. A later successful close frees its name before the callback runs.</summary>
    [Fact]
    public void ReopenedWindowRejectsLateCallbacksFromItsPredecessor()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var editor = Open(app, "editor");
        var ready = new List<Window>();
        app.WindowReady += ready.Add;
        var dirty = true;
        editor.Closing += (_, e) => e.Cancel = dirty;
        Window? replacement = null;
        editor.Closed += () =>
        {
            Assert.False(app.TryGetWindow("editor", out _));
            replacement = Open(app, "editor");
        };

        Assert.Equal(1, app.HandleEvent(editor.Id, Closing, "", ""));
        Assert.Same(editor, app.GetWindow("editor"));
        Assert.Null(replacement);
        dirty = false;
        Assert.Equal(0, app.HandleEvent(editor.Id, Closing, "", ""));
        app.HandleEvent(editor.Id, Closed, "", "");
        Assert.NotNull(replacement);
        Assert.NotEqual(editor.Id, replacement.Id);

        var url = editor.BaseUri.AbsoluteUri;
        Assert.Equal(1, app.HandleEvent(editor.Id, Navigating, url, ""));
        Assert.Equal(0, app.HandleEvent(replacement.Id, Navigating, url, ""));
        app.HandleEvent(editor.Id, Committed, url, "");
        app.HandleEvent(editor.Id, Ready, url, "");
        app.HandleEvent(editor.Id, Closed, "", "");
        app.HandleEvent(replacement.Id, Committed, url, "");
        app.HandleEvent(replacement.Id, Ready, url, "");
        Assert.Same(replacement, Assert.Single(ready));
        Assert.Same(replacement, Assert.Single(app.Windows));
    }

    /// <summary>Repeated loss notifications retire a renderer once and bypass an ordinary user-close veto.</summary>
    [Fact]
    public void RendererRecoveryRetiresTheFailedDocumentExactlyOnce()
    {
        var renderer = new Renderer();
        var builder = SharpiteApp.CreateBuilder().RecoverWebViews(2);
        builder.ComponentFactory = _ => renderer;
        using var app = builder.Build();
        var window = Open(app, "editor");
        var errors = new List<AppError>();
        app.Error += errors.Add;
        window.Closing += (_, e) => e.Cancel = true;
        app.HandleEvent(window.Id, Committed, window.BaseUri.AbsoluteUri, "");

        app.HandleEvent(window.Id, RendererLost, "renderer stopped", "");
        app.HandleEvent(window.Id, RendererLost, "duplicate", "");
        Assert.Equal(1, renderer.Disposals);
        var error = Assert.Single(errors);
        Assert.Equal(("webview", "editor", "renderer stopped"), (error.Source, error.WindowName, error.Message));
        Assert.Equal(0, app.HandleEvent(window.Id, Closing, "", ""));
        app.HandleEvent(window.Id, Closed, "", "");
        Assert.Equal(1, renderer.Disposals);
        Assert.True(app.CanRecover("editor"));
        Assert.False(app.CanRecover("editor"));
    }

    /// <summary>A closed window releases its name immediately, while shutdown waits for its renderer to retire.</summary>
    [Fact]
    public async Task ShutdownWaitsForRendererOfAlreadyClosedWindow()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderer = new Renderer(release.Task);
        var builder = SharpiteApp.CreateBuilder();
        builder.ComponentFactory = _ => renderer;
        await using var app = builder.Build();
        var window = Open(app, "notes");
        app.HandleEvent(window.Id, Committed, window.BaseUri.AbsoluteUri, "");
        app.HandleEvent(window.Id, Closed, "", "");

        var cleanup = app.DisposeAsync().AsTask();
        try
        {
            Assert.False(app.TryGetWindow("notes", out _));
            Assert.Equal(1, renderer.Disposals);
            Assert.False(cleanup.IsCompleted);
        }
        finally { release.SetResult(); }

        await cleanup.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, renderer.Disposals);
    }

    /// <summary>Individual permissions do not authorize a related feature or its events.</summary>
    /// <param name="access">The window's only grant.</param>
    /// <param name="allowed">A method available under the grant.</param>
    /// <param name="denied">A related method that needs another grant.</param>
    /// <param name="deniedEvent">An event outside the grant.</param>
    [Theory]
    [InlineData(DesktopAccess.AppInfo, "app.getInfo", "activation.getInitialArguments", "activation.activated")]
    [InlineData(DesktopAccess.AppInfo, "app.getInfo", "activation.getInitialFiles", "activation.fileOpened")]
    [InlineData(DesktopAccess.WindowState, "windowState.save", "window.setTitle", "window.changed")]
    [InlineData(DesktopAccess.Theme, "theme.get", "window.setTitleBarTheme", "window.changed")]
    [InlineData(DesktopAccess.Window, "window.setTitleBarTheme", "theme.get", "theme.changed")]
    [InlineData(DesktopAccess.Menus, "menus.popup", "shortcuts.register", "shortcuts.pressed")]
    [InlineData(DesktopAccess.Menus, "menus.popup", "shortcuts.registerMany", "shortcuts.released")]
    [InlineData(DesktopAccess.Shortcuts, "shortcuts.unregister", "menus.popup", "menus.selected")]
    [InlineData(DesktopAccess.WebView, "webView.reload", "storage.clear", "files.dropped")]
    [InlineData(DesktopAccess.WebViewData, "storage.getProfile", "devTools.open", "theme.changed")]
    public async Task GrantsDoNotImplyAdjacentCapabilities(DesktopAccess access, string allowed, string denied,
        string deniedEvent)
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var owner = new Window(app, 1, new WindowOptions("viewer").AllowDesktop(access), null, null);
        var sent = new List<string>();
        var document = new Document(app.Services, app.Exports, null, "viewer-page", _ => { }, sent.Add, owner: owner);
        try
        {
            var operation = DesktopMethod.Prefix + denied;
            var subscription = DesktopMethod.Prefix + deniedEvent;
            Assert.NotNull(owner.ResolveDesktop(DesktopMethod.Prefix + allowed, document));
            Assert.Null(owner.ResolveDesktop(operation, document));
            document.Receive(new("subscribe", subscription));
            Assert.False(document.Observes(subscription));
            document.Receive(new("invoke", operation, 17, JsonElement.Parse("[]")));
            var reply = JsonSerializer.Deserialize(Assert.Single(sent), BridgeJson.Default.Envelope)!;
            Assert.Equal(("reply", operation, 17L, "viewer-page", "forbidden"),
                (reply.Kind, reply.Name, reply.Id, reply.DocumentId, reply.Error));
            Assert.Null(reply.Data);
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>Window snapshots are delivered once, with the exact subscribed document and typed state.</summary>
    [Fact]
    public async Task WindowChangedStopsOnUnsubscribeAndDocumentRetirement()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var owner = new Window(app, 1, new WindowOptions("notes").AllowDesktop(DesktopAccess.Window), null, null);
        var sent = new List<string>();
        var document = new Document(app.Services, app.Exports, null, "page-2", _ => { }, sent.Add, owner: owner);
        var state = new WindowState("notes", "Åland", -1200, 40, 800, 600, true, true, false, false,
            false, true, true, 125, true, false);
        document.WindowChanged(state with { Title = "before subscription" });
        document.Receive(new("subscribe", DesktopMethod.Changed));
        document.Receive(new("subscribe", DesktopMethod.Changed));
        document.WindowChanged(state);
        document.Receive(new("unsubscribe", DesktopMethod.Changed));
        document.WindowChanged(state with { Title = "unsubscribed" });
        document.Receive(new("subscribe", DesktopMethod.Changed));
        await document.EndAsync();
        document.WindowChanged(state with { Title = "retired" });

        var message = JsonSerializer.Deserialize(Assert.Single(sent), BridgeJson.Default.Envelope)!;
        Assert.Equal(("event", "desktop:window.changed", "page-2"), (message.Kind, message.Name, message.DocumentId));
        var data = Assert.IsType<JsonElement>(message.Data);
        Assert.True(data.GetProperty("canGoBack").GetBoolean());
        Assert.Equal(state, data.Deserialize(BridgeJson.Default.WindowState));
    }

    /// <summary>Only a committed main window ends cold-start capture of native deep links.</summary>
    [Fact]
    public void SecondaryAndUncommittedWindowsDoNotConsumeStartupActivation()
    {
        using var app = SharpiteApp.CreateBuilder(["notes://initial", "other://ignored"]).DeepLink("notes").Build();
        var main = Open(app, "main");
        var preview = Open(app, "preview");
        var url = main.BaseUri.AbsoluteUri;
        app.HandleEvent(preview.Id, Committed, url, "");
        app.HandleEvent(preview.Id, Ready, url, "");
        app.HandleEvent(0, OpenUrl, "NOTES://preview", "");
        app.HandleEvent(main.Id, Ready, url, "");
        app.HandleEvent(0, OpenUrl, "notes://before-commit", "");
        app.HandleEvent(main.Id, Committed, url, "");
        app.HandleEvent(main.Id, Ready, url, "");
        app.HandleEvent(0, OpenUrl, "notes://later", "");
        Assert.Equal(["notes://initial", "NOTES://preview", "notes://before-commit"], app.GetInitialDeepLinks());
    }

    /// <summary>A rejected launch receives a negative acknowledgement without poisoning the listener or its lock.</summary>
    [Fact]
    public void ActivationSurvivesRejectionAndReleasesOwnershipOnDispose()
    {
        var id = "desktop-reliability-" + Guid.NewGuid().ToString("N");
        var attempts = new ConcurrentQueue<string>();
        using (var primary = ActivationEndpoint.Start(id, args =>
        {
            attempts.Enqueue(args[0]);
            return args[0] == "accepted";
        }, [], out var owns))
        {
            Assert.True(owns);
            Assert.Throws<IOException>(() => ActivationEndpoint.Start(id, _ => false, ["rejected"], out _));
            using var secondary = ActivationEndpoint.Start(id, _ => false, ["accepted"], out var ownsSecondary);
            Assert.False(ownsSecondary);
            Assert.Equal(["rejected", "accepted"], attempts);
        }

        using var next = ActivationEndpoint.Start(id, _ => true, [], out var ownsNext);
        Assert.True(ownsNext);
        Assert.NotNull(next);
    }

    /// <summary>Activation budgets include every UTF-8 byte and length field. Decoding must consume the entire frame.</summary>
    [Fact]
    public void ActivationFramesEnforceAggregateByteLimitsAndStrictUtf8()
    {
        // Two arguments use 12 bytes for the count and lengths, leaving 65,524 bytes of payload.
        string[] exact = [new string('å', 32761), "β"];
        var frame = ActivationEndpoint.Encode(exact);
        Assert.Equal(65536, frame.Length);
        Assert.Equal(exact, ActivationEndpoint.Decode(frame));
        Assert.Throws<ArgumentException>(() => ActivationEndpoint.Encode([exact[0], "β!"]));
        Assert.Throws<ArgumentException>(() => ActivationEndpoint.Decode([.. frame, 0]));
        Assert.Throws<ArgumentException>(() => ActivationEndpoint.Decode([.. ActivationEndpoint.Encode([]), 0]));
        Assert.Throws<ArgumentException>(() => ActivationEndpoint.Decode(frame[..^1]));
        frame[^1] = 0xff;
        Assert.Throws<DecoderFallbackException>(() => ActivationEndpoint.Decode(frame));
    }

    private sealed class Renderer(Task? disposal = null) : IComponentHost
    {
        internal int Disposals { get; private set; }
        public void Receive(Uri uri, string message) => throw new InvalidOperationException("Unexpected renderer message.");
        public ValueTask DisposeAsync()
        {
            Disposals++;
            return new ValueTask(disposal ?? Task.CompletedTask);
        }
    }
}
