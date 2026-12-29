using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the desktop capability boundary without opening windows or reading the clipboard.</summary>
public sealed class DesktopTests
{
    /// <summary>A static webview has no bridge or desktop capabilities, even when the builder requested them.</summary>
    [Fact]
    public async Task DisabledPageJavaScriptDoesNotExposeTheBridge()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("static").AllowDesktop(DesktopAccess.Window).DisablePageJavaScript();
        var disabled = new Window(app, 1, options, null, null);
        Assert.Empty(disabled.BuildBridge().Script);
        Assert.Empty(disabled.BuildBridge().Origins);
        Assert.False(disabled.Permits(DesktopAccess.Window));

        options.DisablePageJavaScript(false);
        var enabled = new Window(app, 2, options, null, null);
        Assert.NotEmpty(enabled.BuildBridge().Script);
        Assert.True(enabled.Permits(DesktopAccess.Window));
        Assert.Empty(disabled.BuildBridge().Script);
    }

    /// <summary>A viewer does not inject a bridge, permit desktop calls or create a Razor host, even during development.</summary>
    [Theory]
    [InlineData("/guide/intro.htm#usage", false)]
    [InlineData("/preview.html", false)]
    [InlineData("/index.html#preview", true)]
    [InlineData("/#/preview", true)]
    public async Task LocalViewersHaveNoHostAccess(string page, bool vite)
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("preview");
        options.ConfigureViewer(page, "Preview", 640, 480, vite);
        Assert.Equal((page, "Preview", 640, 480), (options.Page, options.Caption, options.Width, options.Height));
        Assert.Null(options.Remote);
        Assert.Equal(DesktopAccess.None, options.Access);
        Assert.Empty(options.Grants);
        // Even a later grant cannot turn a viewer into a host-connected page.
        options.AllowDesktop(Enum.GetValues<DesktopAccess>().Aggregate((a, b) => a | b)).AllowStore("preferences")
            .AllowHttp("https://api.example.invalid/").AllowWebSocket("wss://api.example.invalid/")
            .AllowOpenerPath(Path.GetTempPath(), OpenerAccess.Open | OpenerAccess.Reveal, includeDescendants: true)
            .AllowFileRoot("work", FileRootAccess.ReadWrite | FileRootAccess.Delete | FileRootAccess.Watch);
        var viewer = new Window(app, 1, options, _ => throw new InvalidOperationException("Unexpected Razor host"),
            vite ? new Uri("http://127.0.0.1:4173/") : null);
        var (script, origins) = viewer.BuildBridge();
        Assert.Empty(script);
        Assert.Empty(origins);
        var url = new Uri(viewer.BaseUri, page).AbsoluteUri;
        Assert.True(viewer.CanNavigate(url));
        Assert.False(viewer.CanNavigate("https://example.org/"));
        Assert.False(viewer.CanNavigate(new Uri(viewer.BaseUri, "/@fs/path/index.html").AbsoluteUri));
        Assert.False(viewer.CanNavigate(new Uri(viewer.BaseUri, "/src/secret.html").AbsoluteUri));
        Assert.False(viewer.CanNavigate(new Uri(viewer.BaseUri, "/index.html?raw").AbsoluteUri));
        viewer.Committed(url);
        var document = new Document(app.Services, app.Exports, null, "viewer", _ => { }, _ => { }, owner: viewer);
        try
        {
            foreach (var method in DesktopMethod.All) Assert.Null(viewer.ResolveDesktop(method.WireName, document));
            foreach (var item in DesktopMethod.Events) Assert.False(viewer.PermitsEvent(DesktopMethod.Prefix + item.Name));
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>Viewer pages must be local HTML entries and cannot point to source files or development endpoints.</summary>
    [Theory]
    [InlineData("https://example.org/index.html")]
    [InlineData("//example.org/index.html")]
    [InlineData("file:///C:/test.html")]
    [InlineData("javascript:alert(1)")]
    [InlineData("index.html")]
    [InlineData("/../index.html")]
    [InlineData("/assets/./index.html")]
    [InlineData("/%2e%2e/index.html")]
    [InlineData(@"/assets\index.html")]
    [InlineData("/dist/index.html")]
    [InlineData("/src/index.html")]
    [InlineData("/_framework/index.html")]
    [InlineData("/node_modules/index.html")]
    [InlineData("/sharpite/index.html")]
    [InlineData("/@fs/absolute/index.html")]
    [InlineData("/@vite/client")]
    [InlineData("/index.html?raw")]
    [InlineData("/index.html?import")]
    [InlineData("/script.js")]
    [InlineData("/page\0.html")]
    public void RejectsNonViewerPages(string page)
    {
        var options = new WindowOptions("viewer");
        foreach (var vite in new[] { false, true })
            Assert.Throws<ArgumentException>(() => options.ConfigureViewer(page, "Preview", 640, 480, vite));
    }

    /// <summary>Vite only opens the app entry, and captions and logical dimensions are bounded.</summary>
    [Fact]
    public void ValidatesViewerConfiguration()
    {
        var options = new WindowOptions("viewer");
        Assert.Throws<ArgumentException>(() => options.ConfigureViewer("/preview.html", "Preview", 640, 480, true));
        Assert.Throws<ArgumentException>(() => options.ConfigureViewer("/", " ", 640, 480, false));
        Assert.Throws<ArgumentException>(() => options.ConfigureViewer("/", "a\nb", 640, 480, false));
        Assert.Throws<ArgumentException>(() => options.ConfigureViewer("/", new string('a', 257), 640, 480, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.ConfigureViewer("/", "Preview", 0, 480, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.ConfigureViewer("/", "Preview", 640, 8193, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.ConfigureViewer("/", "Preview", 8193, 480, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.ConfigureViewer("/", "Preview", 640, -1, false));
    }

    /// <summary>Desktop bindings require a local caller and an explicit per-window grant.</summary>
    [Fact]
    public async Task GrantsStayWithTheCallingWindow()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        Window Create(string name, Action<WindowOptions> configure)
        {
            var options = new WindowOptions(name);
            configure(options);
            return app.Create(options, _ => null, (_, _) => 1, _ => { });
        }
        var editor = Create("editor", w => w.AllowDesktop(DesktopAccess.ClipboardWrite).AllowDesktop(DesktopAccess.Window));
        var frame = Create("frame", w => w.AllowWindowDecorations());
        var overlay = Create("overlay", w => w.AllowWindowInputChanges());
        var workspace = Create("workspace", w => w.AllowWindowWorkspaceChanges());
        var taskbar = Create("taskbar", w => w.AllowWindowTaskbarChanges());
        var input = Create("input", w => w.AllowWindowEnabledChanges());
        var cursorReader = Create("cursor-reader", w => w.AllowCursorPositionRead());
        var cursorMover = Create("cursor-mover", w => w.AllowWindowCursorPositionChanges());
        var cursorGrab = Create("cursor-grab", w => w.AllowWindowCursorGrab());
        var cursorIcon = Create("cursor-icon", w => w.AllowWindowCursorIconChanges());
        var cursorVisibility = Create("cursor-visibility", w => w.AllowWindowCursorVisibilityChanges());
        var macTitleBar = Create("mac-title-bar", w => w.AllowMacTitleBarStyleChanges());
        var macTheme = Create("mac-theme", w => w.AllowMacWindowThemeRead());
        var shadow = Create("shadow", w => w.AllowWindowShadowChanges());
        var resize = Create("resize", w => w.AllowWindowResizeDragging());
        var capture = Create("capture", w => w.AllowWindowContentProtectionChanges());
        var buttons = Create("buttons", w => w.AllowWindowCaptionButtonChanges());
        var bottom = Create("bottom", w => w.AllowWindowBottomPlacementChanges());
        var simpleFullscreen = Create("simple-fullscreen", w => w.AllowWindowSimpleFullscreen());
        var fullscreen = Create("fullscreen", w => w.AllowWindowFullscreenPlacement());
        var permission = Create("permissions", w => w.AllowNotificationPermissionChecks());
        var taskbarIcon = Create("taskbar-icon", w => w.AllowTaskbarOverlayIcon("busy", "busy.ico"));
        var viewer = Create("viewer", _ => { });
        var remote = Create("remote", w => w.Navigate("https://example.org").AllowDesktop(DesktopAccess.Window)
            .AllowWindowWorkspaceChanges().AllowWindowTaskbarChanges().AllowWindowEnabledChanges()
            .AllowCursorPositionRead().AllowWindowCursorPositionChanges().AllowMacTitleBarStyleChanges()
            .AllowMacWindowThemeRead()
            .AllowWindowCursorGrab()
            .AllowWindowCursorIconChanges().AllowWindowCursorVisibilityChanges()
            .AllowWindowShadowChanges().AllowWindowResizeDragging()
            .AllowWindowContentProtectionChanges().AllowWindowCaptionButtonChanges()
            .AllowWindowBottomPlacementChanges().AllowWindowSimpleFullscreen().AllowWindowFullscreenPlacement()
            .AllowNotificationPermissionChecks()
            .AllowTaskbarOverlayIcon("busy", "busy.ico")
            .AllowOrigin("https://example.org", "desktop:window.getState"));
        Assert.Equal([editor, frame, overlay, workspace, taskbar, input, cursorReader, cursorMover,
            cursorGrab, cursorIcon, cursorVisibility, macTitleBar, macTheme, shadow, resize,
            capture, buttons, bottom, simpleFullscreen,
            fullscreen, permission, taskbarIcon, viewer, remote], app.Windows);
        foreach (var window in app.Windows)
        {
            var replies = new List<Envelope>();
            var document = new Document(app.Services, app.Exports, null, "doc", _ => { },
                json => replies.Add(JsonSerializer.Deserialize(json, BridgeJson.Default.Envelope)!), owner: window);
            foreach (var method in DesktopMethod.All)
            {
                var permitted = method.Name == "window.setDecorations" ? window == frame :
                    method.Name is "window.setIgnoreCursorEvents" or "window.setFocusable" ? window == overlay :
                    method.Name == "window.setVisibleOnAllWorkspaces" ? window == workspace :
                    method.Name == "window.setTaskbarVisible" ? window == taskbar :
                    method.Name is "window.getInputEnabled" or "window.setInputEnabled" ? window == input :
                    method.Name == "window.getCursorPosition" ? window == cursorReader :
                    method.Name == "window.setCursorPosition" ? window == cursorMover :
                    method.Name == "window.setCursorGrab" ? window == cursorGrab :
                    method.Name == "window.setCursorIcon" ? window == cursorIcon :
                    method.Name == "window.setCursorVisible" ? window == cursorVisibility :
                    method.Name == "window.setMacTitleBarStyle" ? window == macTitleBar :
                    method.Name == "window.getMacEffectiveTheme" ? window == macTheme :
                    method.Name is "window.getShadow" or "window.setShadow" ? window == shadow :
                    method.Name == "window.startResizeDragging" ? window == resize :
                    method.Name is "window.getContentProtected" or "window.setContentProtected" ? window == capture :
                    method.Name is "window.getMinimizable" or "window.setMinimizable" or "window.getMaximizable" or
                        "window.setMaximizable" or "window.getClosable" or "window.setClosable" ? window == buttons :
                    method.Name is "window.getAlwaysOnBottom" or "window.setAlwaysOnBottom" ? window == bottom :
                    method.Name == "window.setSimpleFullscreen" ? window == simpleFullscreen :
                    method.Name == "window.setFullscreenOnMonitor" ? window == fullscreen :
                    method.Name is "notifications.getPermission" or "notifications.requestPermission" ? window == permission :
                    method.Name == "taskbar.setOverlayIcon" ? window == taskbarIcon :
                    window == editor && (method.Group == "window" || method.Name is "clipboard.writeText" or "clipboard.clear");
                Assert.Equal(permitted, window.ResolveDesktop(method.WireName, document) is not null);
            }
            document.Receive(new("invoke", "desktop:clipboard.readText", 1, JsonElement.Parse("[]")));
            document.Receive(new("invoke", "desktop:window.unknown", 2, JsonElement.Parse("[]")));
            Assert.Equal(2, replies.Count);
            Assert.All(replies, reply => Assert.Equal("forbidden", reply.Error));
            document.Receive(new("subscribe", DesktopMethod.Changed));
            Assert.Equal(window == editor, document.ObservesWindow);
            document.Receive(new("unsubscribe", DesktopMethod.Changed));
            Assert.False(document.ObservesWindow);
            await document.EndAsync();
        }
    }

    /// <summary>An ordinary origin allowlist cannot grant desktop operations.</summary>
    [Fact]
    public async Task RemoteGrantsDoNotAuthorizeDesktopAccess()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var owner = new Window(app, 1, new WindowOptions("doc").AllowDesktop(DesktopAccess.Window), null, null);
        const string operation = "desktop:window.getState";
        var sent = new List<string>();
        var doc = new Document(app.Services, app.Exports, new HashSet<string> { operation, DesktopMethod.Changed },
            "doc", _ => { }, sent.Add, owner: owner);
        doc.Receive(new("subscribe", DesktopMethod.Changed));
        doc.Receive(new("invoke", operation, 1, JsonElement.Parse("[]")));
        Assert.False(doc.ObservesWindow);
        Assert.Equal("forbidden", JsonSerializer.Deserialize(Assert.Single(sent), BridgeJson.Default.Envelope)!.Error);
        await doc.EndAsync();
    }

    /// <summary>Only web URLs without credentials go to the OS URL opener.</summary>
    [Theory]
    [InlineData("file:///C:/test.txt")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://guest@example.org/")]
    [InlineData("http://example.org/\0test")]
    [InlineData("https://example.org/\r\nnext")]
    [InlineData(@"https://example.org\foo")]
    [InlineData("//example.org")]
    public void RejectsNonWebTargets(string url) => Assert.Throws<ArgumentException>(() => DesktopInput.WebUrl(url));

    /// <summary>Titles, dimensions, zoom and suggested filenames are validated before dispatch.</summary>
    [Fact]
    public async Task ValidatesArgumentsWithoutOpeningAWindow()
    {
        Assert.Equal("https://example.org/a%20b", DesktopInput.WebUrl("https://example.org/a b"));
        Assert.Equal("café.txt", DesktopInput.FileName("café.txt"));
        Assert.Throws<ArgumentException>(() => DesktopInput.FileName(@"..\a"));
        Assert.Throws<ArgumentException>(() => DesktopInput.FileName("/etc/config"));
        Assert.Throws<ArgumentException>(() => DesktopInput.FileName("C:test"));
        var options = new WindowOptions("doc").MinSize(320, 240).MaxSize(1280, 900).Center().Position(-25, 50);
        Assert.Equal((-25, 50), options.Origin);
        Assert.False(options.Centered);
        Assert.Null(options.Center().Origin);
        Assert.Throws<ArgumentException>(() => options.MaxSize(800, 200));
        Assert.Throws<ArgumentException>(() => options.MinSize(1300, 500));
        Assert.Throws<ArgumentException>(() => options.Title("hidden\0title"));
        await using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, options, null, null);
        Assert.Throws<ArgumentOutOfRangeException>(() => window.SetZoom(24));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.SetZoom(501));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.SetMinSize(0, 40));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.SetSizeConstraints(new(MinHeight: 0)));
        Assert.Throws<ArgumentException>(() => window.SetSizeConstraints(new(MinWidth: 600, MaxWidth: 500)));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.SetSize(-1, 200));
        await Assert.ThrowsAsync<InvalidOperationException>(window.GetStateAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(window.GetDisplaysAsync);
    }

    /// <summary>Independent bounds replace the startup limits as a unit and preserve unmodified dimensions.</summary>
    [Fact]
    public void ContentSizeConstraintsReplaceBothPairs()
    {
        var options = new WindowOptions("doc").MinSize(320, 240).MaxSize(1280, 900);
        options.SizeConstraints(new(MinWidth: 1500));
        Assert.Equal(default, options.Minimum);
        Assert.Equal(default, options.Maximum);
        Assert.Equal(new WindowSizeConstraints(MinWidth: 1500), options.ContentSizeLimits);
        Assert.Throws<ArgumentException>(() => options.MaxSize(1400, 800));
        Assert.Equal(new WindowSizeConstraints(MinWidth: 1500), options.ContentSizeLimits);
        options.MaxSize(1800, 800);
        Assert.Equal(new WindowSizeConstraints(MinWidth: 1500, MaxWidth: 1800, MaxHeight: 800), options.ContentSizeLimits);
        options.SizeConstraints(default);
        Assert.Equal(default(WindowSizeConstraints), options.ContentSizeLimits);
    }

    /// <summary>A close veto is evaluated afresh for each request.</summary>
    [Fact]
    public async Task ClosingCanBeCancelled()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("editor"), null, null);
        var dirty = true;
        window.Closing += (_, e) => e.Cancel = dirty;
        Assert.True(window.CancelClose());
        dirty = false;
        Assert.False(window.CancelClose());
    }

    /// <summary>Directory results preserve missing folders as JSON null, matching their declared type.</summary>
    [Fact]
    public void MissingFoldersAreExplicitlyNull()
    {
        var paths = new DesktopPaths(null, null, null, null, null, null, "tmp") { Resource = "tmp" };
        var json = JsonSerializer.SerializeToElement(paths, DesktopJson.Default.DesktopPaths);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("documents").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("downloads").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("music").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("videos").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("appSpecificData").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("runtime").ValueKind);
        Assert.Equal("tmp", json.GetProperty("temp").GetString());
    }

    /// <summary>App roots use a stable, safe component even for path-like identities.</summary>
    [Fact]
    public void AppDirectoryRootsUseStorageKey()
    {
        var first = UserDirectories.Roots("../unsafe/app");
        var second = UserDirectories.Roots("../unsafe/app");
        Assert.Equal(first, second);
        if (first.AppSpecificData is not null)
        {
            Assert.Equal(SharpiteApp.StorageKey("../unsafe/app"), Path.GetFileName(first.AppSpecificData));
            Assert.Equal(Path.Combine(first.Data!, "Sharpite", SharpiteApp.StorageKey("../unsafe/app")), first.AppSpecificData);
        }
        Assert.Null(UserDirectories.Absolute("relative/path"));
        var home = Path.GetFullPath("test-home");
        Assert.Equal(Path.Join(home, ".cache"), UserDirectories.ResolveXdgRoot("relative", home, ".cache"));
        Assert.Null(UserDirectories.ResolveXdgRoot(null, null, ".cache"));
        Assert.Equal(home, UserDirectories.ResolveXdgRoot(home, null, ".cache"));
    }
}
