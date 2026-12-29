using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Desktop feature contracts and lifecycle checks without changing desktop settings.</summary>
public sealed class FeatureTests
{
    /// <summary>Account access is opt-in and rejected when WebView2 isn't selected.</summary>
    [Fact]
    public void WindowsSingleSignOnRequiresExplicitSystemWebViewOptIn()
    {
        var builder = SharpiteApp.CreateBuilder();
        Assert.False(builder.WebView2SingleSignOn);
        Assert.Same(builder, builder.UseWebView2SingleSignOn());
        Assert.True(builder.WebView2SingleSignOn);
        if (!Native.Windows)
            Assert.Throws<InvalidOperationException>(() => builder.Build());
        builder.UseBackend(WebViewBackend.Chromium);
        Assert.Throws<InvalidOperationException>(() => builder.Build());
        using var app = builder.UseWebView2SingleSignOn(false).Build();
        Assert.False(builder.WebView2SingleSignOn);
        Assert.Equal(WebViewBackend.Chromium, app.Backend);
    }

    /// <summary>Fixed Version directories resolve beneath the app output on either build host.</summary>
    [Fact]
    public void FixedWebView2DirectoryIsAnExplicitPublishRelativeOption()
    {
        var builder = SharpiteApp.CreateBuilder();
        Assert.Null(builder.FixedWebView2Runtime);
        Assert.Same(builder, builder.UseFixedWebView2Runtime());
        Assert.Equal("webview2", builder.FixedWebView2Runtime);
        builder.UseFixedWebView2Runtime("browser\\pinned runtime");
        Assert.Equal(Path.Combine("browser", "pinned runtime"), builder.FixedWebView2Runtime);
        builder.UseFixedWebView2Runtime("./browser/pinned runtime/");
        Assert.Equal(Path.Combine("browser", "pinned runtime"), builder.FixedWebView2Runtime);

        foreach (var invalid in new[] { "", ".", "..", "browser/../other", "/browser", @"C:\browser", "C:browser", "browser:stream" })
            Assert.Throws<ArgumentException>(() => builder.UseFixedWebView2Runtime(invalid));
        Assert.Equal(Path.Combine("browser", "pinned runtime"), builder.FixedWebView2Runtime);
    }

    /// <summary>Old adapters must fail before any callback registration.</summary>
    [Fact]
    public void RequiresMatchingAbi()
    {
        Native.EnsureCompatible(() => Native.AbiVersion);
        Assert.Contains("ABI", Assert.Throws<InvalidOperationException>(() => Native.EnsureCompatible(() => 1)).Message);
        var error = Assert.Throws<InvalidOperationException>(() =>
            Native.EnsureCompatible(() => throw new EntryPointNotFoundException()));
        Assert.IsType<EntryPointNotFoundException>(error.InnerException);
    }

    /// <summary>Open recreates a destroyed main window once while retaining its configuration.</summary>
    [Fact]
    public void ReopensDestroyedMainWindow()
    {
        var builder = SharpiteApp.CreateBuilder().MainWindow(w => w.Title("Original").Profile("main"))
            .UseTray(t => t.HideOnClose(false));
        using var app = builder.Build();
        Window Create(WindowOptions options) => app.Create(options, _ => null, (_, _) => 1, _ => { });
        var main = app.EnsureMainWindow(Create);
        var second = Create(new("second"));
        app.HandleEvent(main.Id, 6, "", "");
        Assert.False(app.TryGetWindow("main", out _));
        var reopened = app.EnsureMainWindow(Create);
        Assert.NotSame(main, reopened);
        Assert.Same(reopened, app.EnsureMainWindow(Create));
        Assert.Same(second, app.GetWindow("second"));
        Assert.Equal("Original", reopened.Options.Caption);
        Assert.Equal("main", reopened.Profile);
    }

    /// <summary>Named management uses a creation-ordered snapshot and cannot address remote windows.</summary>
    [Fact]
    public void NamedWindowManagementOnlyAddressesOpenLocalWindows()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        Window Create(WindowOptions options) => app.Create(options, _ => null, (_, _) => 1, _ => { });
        var editor = Create(new("main"));
        Create(new WindowOptions("remote").Navigate("https://example.org"));
        Create(new("about"));
        Assert.Equal(["main", "about"], app.ListWindowNames());
        Assert.True(app.FocusWindow("main"));
        Assert.True(app.CloseWindow("main"));
        Assert.False(app.FocusWindow("remote"));
        Assert.False(app.CloseWindow("remote"));
        Assert.False(app.FocusWindow("missing"));
        Assert.False(app.CloseWindow("missing"));
        app.HandleEvent(editor.Id, 6, "", "");
        Assert.Equal(["about"], app.ListWindowNames());
        Assert.False(app.FocusWindow("main"));
        Assert.False(app.CloseWindow("main"));
    }

    /// <summary>Local viewers cannot replace startup windows or create invalid native identifiers.</summary>
    [Theory]
    [InlineData("main")]
    [InlineData("MAIN")]
    [InlineData("Settings")]
    [InlineData(" ")]
    [InlineData("_private")]
    [InlineData("viewer\0suffix")]
    [InlineData("a/b")]
    [InlineData("a.b")]
    [InlineData("a:b")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789abcdefghijklmnopqrstuvwxyz012")]
    public void ViewerNamesCannotImpersonateAppWindows(string name)
    {
        using var app = SharpiteApp.CreateBuilder().Window("settings", w => w.Title("Preferences")).Build();
        Assert.Throws<ArgumentException>(() => app.OpenLocalWindow(name, "/", "Preview", 640, 480));
        Assert.Empty(app.Windows);
    }

    /// <summary>Identity, arguments, storage keys and recovery limits are scoped to one application.</summary>
    [Fact]
    public void IdentitySeparatesProfilesAndRecoveryBudgets()
    {
        string[] args = ["a b"];
        using var app = SharpiteApp.CreateBuilder(args).Identity("org.test.first", "First", "2.3.4").RecoverWebViews().Build();
        using var other = SharpiteApp.CreateBuilder().Identity("org.test.other", "Other").Build();
        args[0] = "";
        Assert.Equal("a b", app.GetInitialArguments().Single());
        Assert.Equal(("org.test.first", "First", "2.3.4"), (app.Info.Id, app.Info.Name, app.Info.Version));
        static string Key(SharpiteApp owner, string profile) =>
            new Window(owner, 1, new WindowOptions("one").Profile(profile), null, null).ProfileKey;
        Assert.NotEqual(Key(app, "default"), Key(other, "default"));
        Assert.Matches("^[A-F0-9]{32}$", Key(app, "../../unsafe"));
        Assert.NotEqual(Key(app, "a"), Key(app, "A"));
        Assert.True(app.CanRecover("main"));
        Assert.False(app.CanRecover("main"));
        Assert.True(app.CanRecover("other"));
        Assert.False(other.CanRecover("main"));
        Assert.Throws<ArgumentException>(() => SharpiteApp.CreateBuilder().Identity("../x", "bad"));
    }

    /// <summary>Startup arguments are separately configured and copied.</summary>
    [Fact]
    public void StartupArgumentsDoNotInheritTheCurrentLaunch()
    {
        var builder = SharpiteApp.CreateBuilder(["--open", "current.txt"]);
        Assert.Empty(builder.StartupArguments);
        string[] configured = ["--background", "", "two words", "café"];
        builder.WithStartupArguments(configured);
        configured[0] = "--modified";
        Assert.Equal(["--background", "", "two words", "café"], builder.StartupArguments);
        Assert.Equal(["--open", "current.txt"], builder.Arguments);
        Assert.Throws<ArgumentException>(() => builder.WithStartupArguments("embedded\0nul"));
        Assert.Throws<ArgumentException>(() => builder.WithStartupArguments("\uD800"));
    }

    /// <summary>Every desktop method and event has an explicit local permission with no remote fallback.</summary>
    [Fact]
    public async Task GrantsCoverAllMethodsAndEvents()
    {
        using var app = SharpiteApp.CreateBuilder().AddStore("preferences")
            .RegisterOpener("viewer", NamedDesktopOpenerTests.ApplicationPath).Build();
        var all = Enum.GetValues<DesktopAccess>().Aggregate((a, b) => a | b);
        foreach (bool remote in new[] { false, true })
        {
            var options = new WindowOptions("test").AllowDesktop(all).AllowStore("preferences")
                .AllowWindowDecorations().AllowWindowInputChanges().AllowWindowWorkspaceChanges().AllowWindowTaskbarChanges()
                .AllowWindowEnabledChanges().AllowWindowContentProtectionChanges().AllowWindowCaptionButtonChanges()
                .AllowCursorPositionRead().AllowWindowCursorPositionChanges().AllowMacTitleBarStyleChanges()
                .AllowMacWindowThemeRead()
                .AllowWindowBottomPlacementChanges()
                .AllowWindowSimpleFullscreen()
                .AllowWindowShadowChanges().AllowWindowResizeDragging()
                .AllowWindowCursorGrab()
                .AllowWindowCursorIconChanges().AllowWindowCursorVisibilityChanges()
                .AllowWindowFullscreenPlacement()
                .AllowFullWebViewDataClearing()
                .AllowNotificationPermissionChecks()
                .AllowTaskbarOverlayIcon("busy", "busy.ico")
                .AllowClipboardHtml().AllowSensitiveClipboardText().AllowClipboardImageRead().AllowClipboardImageWrite()
                .AllowImageDecoding()
                .TrackFileDrags().AllowFileDragEvents()
                .AllowHttp("https://api.example.invalid/").AllowWebSocket("wss://api.example.invalid/")
                .AllowFileTransfers(FileTransferAccess.Upload | FileTransferAccess.Download)
                .AllowCommand("tool", ShellAccess.Execute | ShellAccess.Spawn | ShellAccess.Write | ShellAccess.Kill)
                .AllowDatabase("library", DatabaseAccess.Select | DatabaseAccess.Execute)
                .AllowOpenerPath(Path.GetTempPath(), OpenerAccess.Open | OpenerAccess.Reveal, includeDescendants: true)
                .AllowOpenerUrl("https://support.example.invalid/")
                .AllowOpenerPathWith("viewer", Path.GetTempPath(), includeDescendants: true)
                .AllowOpenerUrlWith("viewer", "https://support.example.invalid/")
                .AllowFileRoot("work", FileRootAccess.ReadWrite | FileRootAccess.Delete | FileRootAccess.Watch)
                .AllowFileAssets()
                .PersistPickedFileSelections()
                .AllowPickedFiles().AllowPickedFolders().AllowSaveFiles();
            if (remote) options.Navigate("https://example.org");
            var owner = new Window(app, 1, options, null, null);
            var doc = new Document(app.Services, app.Exports, null, "id", _ => { }, _ => { }, owner: owner);
            foreach (var method in DesktopMethod.All)
                Assert.Equal(!remote && !method.ClientOnly, owner.ResolveDesktop(method.WireName, doc) is not null);
            foreach (var item in DesktopMethod.Events)
                Assert.Equal(!remote, owner.PermitsEvent(DesktopMethod.Prefix + item.Name));
            Assert.False(owner.PermitsEvent("desktop:theme.unknown"));
            await doc.EndAsync();
        }
    }

    /// <summary>Events obey subscription, capability and document retirement.</summary>
    [Fact]
    public async Task FileDropsStayWithSubscribedDocument()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test").AllowDesktop(DesktopAccess.FileDrops).AcceptFileDrops();
        var owner = new Window(app, 1, options, null, null);
        var sent = new List<string>();
        var doc = new Document(app.Services, app.Exports, null, "id", _ => { }, sent.Add, owner: owner);
        const string drop = "desktop:files.dropped";
        var path = Path.GetFullPath("example.txt");
        string? dropped = null;
        owner.FileDropped += value => dropped = value;
        owner.FileDrop("relative/path");
        Assert.Null(dropped);
        owner.FileDrop(path);
        Assert.Equal(path, dropped);
        doc.DesktopEvent(drop, path);
        doc.Receive(new("subscribe", drop));
        doc.Receive(new("subscribe", "desktop:activation.activated"));
        doc.DesktopEvent("desktop:activation.activated", new[] { "private" });
        doc.DesktopEvent(drop, path);
        doc.Receive(new("unsubscribe", drop));
        doc.DesktopEvent(drop, path);
        await doc.EndAsync();
        doc.DesktopEvent(drop, path);
        var received = JsonSerializer.Deserialize(Assert.Single(sent), BridgeJson.Default.Envelope)!;
        Assert.Equal(path, received.Data?.GetString());
        Assert.Equal("id", received.DocumentId);
    }

    /// <summary>Tracking alone and the legacy file drop grant never expose hover paths to a page.</summary>
    [Fact]
    public async Task FileDragPathsRequireAnIndependentLocalGrant()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        const string drag = DesktopMethod.Prefix + DesktopMethod.FileDragChanged;
        var hostOnly = new Window(app, 1, new WindowOptions("host").TrackFileDrags()
            .AllowDesktop(DesktopAccess.FileDrops), null, null);
        var noTracking = new Window(app, 2, new WindowOptions("untracked").AcceptFileDrops()
            .AllowFileDragEvents(), null, null);
        var remote = new Window(app, 3, new WindowOptions("remote").TrackFileDrags().AllowFileDragEvents()
            .Navigate("https://example.org/"), null, null);
        var trusted = new Window(app, 4, new WindowOptions("trusted").TrackFileDrags()
            .AllowFileDragEvents(), null, null);
        Assert.False(hostOnly.PermitsEvent(drag));
        Assert.False(noTracking.PermitsEvent(drag));
        Assert.False(remote.PermitsEvent(drag));
        Assert.True(trusted.PermitsEvent(drag));
        Assert.False(trusted.PermitsEvent("desktop:files.dropped"));

        var sent = new List<string>();
        var doc = new Document(app.Services, app.Exports, null, "drag-page", _ => { }, sent.Add, owner: trusted);
        doc.Receive(new("subscribe", drag));
        var paths = new[] { Path.GetFullPath("data & tools.txt"), Path.GetFullPath("Δ.txt") };
        var entered = new FileDragEvent(FileDragPhase.Enter, 8, 12, paths);
        var json = JsonSerializer.Serialize(entered, DesktopJson.Default.FileDragEvent);
        var decoded = JsonSerializer.Deserialize(json, DesktopJson.Default.FileDragEvent)!;
        Assert.Equal(FileDragPhase.Enter, decoded.Phase);
        Assert.Equal(paths, decoded.Paths);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("{}", DesktopJson.Default.FileDragEvent));
        doc.DesktopEvent(drag, entered);
        doc.DesktopEvent(drag, new FileDragEvent(FileDragPhase.Leave, null, null, null));
        await doc.EndAsync();
        doc.DesktopEvent(drag, entered);

        Assert.Equal(2, sent.Count);
        var enter = JsonSerializer.Deserialize(sent[0], BridgeJson.Default.Envelope)!.Data!.Value;
        Assert.Equal("enter", enter.GetProperty("phase").GetString());
        Assert.Equal(8d, enter.GetProperty("x").GetDouble());
        Assert.Equal(paths, enter.GetProperty("paths").EnumerateArray().Select(path => path.GetString()));
        var leave = JsonSerializer.Deserialize(sent[1], BridgeJson.Default.Envelope)!.Data!.Value;
        Assert.Equal("leave", Assert.Single(leave.EnumerateObject()).Value.GetString());
    }

    /// <summary>Menu positions include disabled entries and subtree roots. Only commands invoke callbacks.</summary>
    [Fact]
    public void MenuProtocolAndAccelerators()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var clicks = new List<string>();
        var menu = new MenuBuilder().Submenu("File", m => m.Disabled("Unavailable").Separator()
            .Item("Save", "CTRL+Shift+s", () => clicks.Add("save"))
            .Checkbox("Show", false, value => clicks.Add(value.ToString())));
        Assert.Contains("1\t0\t6\tS\tSave", menu.Labels);
        for (var index = -1; index < 6; index++) menu.Click(index, app);
        Assert.Equal(["save", "True"], clicks);
        Assert.Contains("1\t12\t0\t\tShow", menu.Labels);
        menu.Click(4, app);
        Assert.Equal("False", clicks.Last());
        Assert.Throws<ArgumentException>(() => menu.Disabled("label\tfield"));
        Assert.Throws<ArgumentException>(() => Accelerator.Parse("Alt+F25"));
        Assert.Throws<ArgumentException>(() => Accelerator.Parse("Ctrl+Control+S"));
        var popup = MenuBuilder.FromJson(JsonElement.Parse("""
            [{"label":"View","children":[{"separator":true},{"label":"Open","id":"open"}]}]
            """), clicks.Add);
        popup.Click(2, app);
        Assert.Equal("open", clicks.Last());
    }

    /// <summary>Saved placement survives a round trip, excludes disconnected displays and rejects invalid sizes.</summary>
    [Fact]
    public void PlacementRoundTrip()
    {
        var path = Path.GetTempFileName();
        try
        {
            var expected = new Placement(-1600, 100, 860, 540, true);
            expected.Write(path);
            Assert.Equal(expected, Placement.Read(path));
            Assert.True(expected.VisibleOn(new(-1920, 0, 1920, 1080)));
            Assert.False(expected.VisibleOn(new(0, 0, 1920, 1080)));
            (expected with { Width = -1 }).Write(path);
            Assert.Null(Placement.Read(path));
            File.WriteAllText(path, new string('x', 2048));
            Assert.Null(Placement.Read(path));
        }
        finally { File.Delete(path); }
    }

    /// <summary>A non-cooperative service cannot block the caller beyond an opted-in shutdown limit.</summary>
    [Fact]
    public async Task GracePeriodKeepsCleanupAlive()
    {
        var app = SharpiteApp.CreateBuilder().ShutdownTimeout(TimeSpan.FromMilliseconds(20)).Build();
        var stopped = app.Stopping;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Retire(pending.Task);
        AppError? reported = null;
        app.Error += error => reported = error;
        await app.DisposeAsync();
        Assert.True(stopped.IsCancellationRequested);
        Assert.Equal("shutdown", reported?.Source);
        pending.SetResult();
        await app.DisposeAsync();
    }

    /// <summary>Title bar overrides start in system mode and stay local to their window.</summary>
    [Fact]
    public void TitleBarThemeIsPerWindow()
    {
        var editor = new WindowOptions("editor");
        var viewer = new WindowOptions("viewer");
        Assert.Equal(TitleBarTheme.System, editor.FrameTheme);
        Assert.Same(editor, editor.TitleBarTheme(TitleBarTheme.Dark));
        Assert.Equal(TitleBarTheme.Dark, editor.FrameTheme);
        Assert.Equal(TitleBarTheme.System, viewer.FrameTheme);
        Assert.Throws<ArgumentOutOfRangeException>(() => editor.TitleBarTheme((TitleBarTheme)3));
        Assert.Equal(TitleBarTheme.Dark, editor.FrameTheme);
        Assert.Equal(TitleBarTheme.Light, editor.TitleBarTheme(TitleBarTheme.Light).FrameTheme);
        Assert.Equal(TitleBarTheme.System, editor.TitleBarTheme(TitleBarTheme.System).FrameTheme);
    }

    /// <summary>Theme changes are typed and malformed payloads are ignored.</summary>
    [Fact]
    public void ThemeChanged()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var themes = new List<SystemTheme>();
        app.ThemeChanged += themes.Add;
        app.HandleEvent(0, 16, "dark", "");
        app.HandleEvent(0, 16, "invalid", "");
        app.HandleEvent(0, 16, "light", "");
        Assert.Equal([SystemTheme.Dark, SystemTheme.Light], themes);
    }
}
