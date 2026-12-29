using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks every desktop wire name at the managed permission and validation boundaries.</summary>
public sealed class DesktopContractTests
{
    /// <summary>Explicit undefined skips an optional desktop argument, unlike an explicit null.</summary>
    [Fact]
    public void DesktopArgumentsRespectOmissions()
    {
        var progress = DesktopMethod.All.Single(m => m.Name == "taskbar.setProgress");
        Assert.Equal(1, progress.SuppliedCount(1, null));
        Assert.Equal(1, progress.SuppliedCount(2, "01"));
        Assert.Equal(2, progress.SuppliedCount(2, null));
        Assert.Throws<ArgumentException>(() => progress.SuppliedCount(2, "10"));
        Assert.Throws<ArgumentException>(() => progress.SuppliedCount(1, "1"));
        Assert.Throws<ArgumentException>(() => progress.SuppliedCount(2, "0"));
        var open = DesktopMethod.All.Single(m => m.Name == "dialogs.pickFile");
        Assert.Equal(0, open.SuppliedCount(1, "1"));
        foreach (var dialog in DesktopMethod.All.Where(m => m.Name is "dialogs.alert" or "dialogs.confirm"))
        {
            Assert.Equal(2, dialog.SuppliedCount(2, null));
            Assert.Equal(2, dialog.SuppliedCount(3, "001"));
            Assert.Equal(3, dialog.SuppliedCount(3, null));
        }
    }

    /// <summary>Invalid batch entries are rejected before reaching the native shortcut registrar.</summary>
    [Fact]
    public async Task ShortcutBatchValidatesEveryAcceleratorBeforeRegistration()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        Assert.Throws<ArgumentException>(() => app.RegisterShortcuts(["Ctrl+F18", "A"], _ => { }, null));
        Assert.Throws<InvalidOperationException>(() => app.RegisterShortcuts(["Ctrl+F18", "CONTROL + f18"], _ => { }, null));
        Assert.Throws<ArgumentException>(() =>
        {
            _ = app.RegisterGlobalShortcutsAsync(Enumerable.Repeat("Ctrl+F18", SharpiteApp.MaxShortcuts + 1), _ => { });
        });
        app.RegisterShortcuts([], _ => { }, null);
        Assert.Empty(app.GetRegisteredShortcuts(null));
    }

    /// <summary>Database grants preserve statement and operation boundaries when combined.</summary>
    [Fact]
    public void DatabaseStatementsHaveIndependentGrants()
    {
        string[] statements = ["entries"];
        var options = new WindowOptions("library").AllowDatabase("library", DatabaseAccess.Select, statements)
            .AllowDatabase("library", DatabaseAccess.Execute, "insert")
            .AllowDatabase("archive", DatabaseAccess.Select);
        statements[0] = "private";

        Assert.True(options.AllowsDatabase("library", "entries", DatabaseAccess.Select));
        Assert.True(options.AllowsDatabase("library", "insert", DatabaseAccess.Execute));
        Assert.True(options.AllowsDatabase("archive", "entries", DatabaseAccess.Select));
        Assert.False(options.AllowsDatabase("library", "private", DatabaseAccess.Select));
        Assert.False(options.AllowsDatabase("library", "insert", DatabaseAccess.Select));
        Assert.False(options.AllowsDatabase("library", "entries", DatabaseAccess.Execute));
        Assert.False(options.AllowsDatabase("archive", "insert", DatabaseAccess.Execute));
    }

    private static readonly DesktopAccess All = Enum.GetValues<DesktopAccess>().Aggregate((a, b) => a | b);

    /// <summary>A single capability must expose precisely its own methods and subscriptions.</summary>
    /// <param name="access">The window's only capability.</param>
    /// <param name="group">The JavaScript namespace associated with this capability.</param>
    [Theory]
    [InlineData(DesktopAccess.Window, "window")]
    [InlineData(DesktopAccess.WebView, "webView")]
    [InlineData(DesktopAccess.Dialogs, "dialogs")]
    [InlineData(DesktopAccess.ClipboardRead, "clipboard")]
    [InlineData(DesktopAccess.ClipboardWrite, "clipboard")]
    [InlineData(DesktopAccess.LogWrite, "log")]
    [InlineData(DesktopAccess.Browser, "browser")]
    [InlineData(DesktopAccess.Notifications, "notifications")]
    [InlineData(DesktopAccess.AppInfo, "app")]
    [InlineData(DesktopAccess.AppLifecycle, "app")]
    [InlineData(DesktopAccess.AppExit, "app")]
    [InlineData(DesktopAccess.AppRestart, "app")]
    [InlineData(DesktopAccess.OsInfo, "os")]
    [InlineData(DesktopAccess.HostName, "os")]
    [InlineData(DesktopAccess.WindowManagement, "windows")]
    [InlineData(DesktopAccess.Paths, "paths")]
    [InlineData(DesktopAccess.Displays, "screen")]
    [InlineData(DesktopAccess.Theme, "theme")]
    [InlineData(DesktopAccess.FileDrops, "files")]
    [InlineData(DesktopAccess.Activation, "activation")]
    [InlineData(DesktopAccess.Shortcuts, "shortcuts")]
    [InlineData(DesktopAccess.Menus, "menus")]
    [InlineData(DesktopAccess.Taskbar, "taskbar")]
    [InlineData(DesktopAccess.AppActions, "appActions")]
    [InlineData(DesktopAccess.Settings, "settings")]
    [InlineData(DesktopAccess.WebViewData, "storage")]
    [InlineData(DesktopAccess.DevTools, "devTools")]
    [InlineData(DesktopAccess.Startup, "startup")]
    [InlineData(DesktopAccess.WindowState, "windowState")]
    [InlineData(DesktopAccess.UpdaterCheck, "updater")]
    [InlineData(DesktopAccess.UpdaterInstall, "updater")]
    public async Task SinglePermissionIsIsolatedAcrossTheEntireContract(DesktopAccess access, string group)
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var owner = new Window(app, 1, new WindowOptions("local").AllowDesktop(access), null, null);
        var document = new Document(app.Services, app.Exports, null, "local", _ => { }, _ => { }, owner: owner);
        try
        {
            var methods = DesktopMethod.All.Where(m => m.Group == group && !m.IsScopedPicker).ToArray();
            Assert.NotEmpty(methods);
            var expected = access switch
            {
                DesktopAccess.AppInfo => ["desktop:app.getInfo", "desktop:app.getFrameworkVersion"],
                DesktopAccess.AppLifecycle => ["desktop:app.show", "desktop:app.hide", "desktop:app.quit"],
                DesktopAccess.AppExit => ["desktop:app.exit"],
                DesktopAccess.AppRestart => ["desktop:app.restart"],
                DesktopAccess.OsInfo => ["desktop:os.getInfo"],
                DesktopAccess.HostName => ["desktop:os.getHostName"],
                DesktopAccess.Window => methods.Where(m => m.Name is not ("window.setDecorations" or
                    "window.setIgnoreCursorEvents" or "window.setFocusable" or "window.setVisibleOnAllWorkspaces" or
                    "window.setTaskbarVisible" or "window.getInputEnabled" or "window.setInputEnabled" or
                    "window.getContentProtected" or "window.setContentProtected" or "window.getMinimizable" or
                    "window.setMinimizable" or "window.getMaximizable" or "window.setMaximizable" or
                    "window.getClosable" or "window.setClosable" or "window.getAlwaysOnBottom" or
                    "window.setAlwaysOnBottom" or "window.setSimpleFullscreen" or "window.setFullscreenOnMonitor" or
                    "window.setMacTitleBarStyle" or "window.getCursorPosition" or "window.setCursorPosition" or
                    "window.getShadow" or "window.setShadow" or "window.startResizeDragging" or "window.setCursorGrab" or
                    "window.setCursorIcon" or "window.setCursorVisible" or
                    "window.getMacEffectiveTheme")).Select(m => m.WireName).ToArray(),
                DesktopAccess.ClipboardRead => ["desktop:clipboard.readText"],
                DesktopAccess.ClipboardWrite => ["desktop:clipboard.writeText", "desktop:clipboard.clear"],
                DesktopAccess.Notifications => ["desktop:notifications.show", "desktop:notifications.send"],
                DesktopAccess.Taskbar => methods.Where(m => m.Name != "taskbar.setOverlayIcon").Select(m => m.WireName).ToArray(),
                DesktopAccess.WebViewData => ["desktop:storage.getProfile", "desktop:storage.clear"],
                DesktopAccess.UpdaterCheck => ["desktop:updater.isAvailable", "desktop:updater.check"],
                DesktopAccess.UpdaterInstall => ["desktop:updater.download", "desktop:updater.discard", "desktop:updater.install"],
                _ => methods.Select(m => m.WireName).ToArray()
            };
            var actual = DesktopMethod.All.Where(m => owner.ResolveDesktop(m.WireName, document) is not null);
            Assert.Equal(expected.Order(), actual.Select(m => m.WireName).Order());
            foreach (var item in DesktopMethod.Events)
            {
                var route = DesktopMethod.Prefix + item.Name;
                document.Receive(new("subscribe", route));
                Assert.Equal(access is not (DesktopAccess.LogWrite or DesktopAccess.UpdaterCheck) &&
                    item.Name != DesktopMethod.FileDragChanged &&
                    item.Name.StartsWith(group + ".", StringComparison.Ordinal), document.Observes(route));
                document.Receive(new("unsubscribe", route));
                Assert.False(document.Observes(route));
            }
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>Reading the window's native appearance needs an independent local grant.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public async Task MacEffectiveThemeRequiresItsOwnLocalGrant(bool remote, bool grant, bool expected)
    {
        const string theme = "desktop:window.getMacEffectiveTheme";
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test").AllowDesktop(DesktopAccess.Theme);
        if (grant) options.AllowMacWindowThemeRead();
        if (remote) options.Navigate("https://example.invalid").AllowOrigin("https://example.invalid", theme);
        var owner = new Window(app, 1, options, null, null);
        var document = new Document(app.Services, app.Exports, remote ? new HashSet<string> { theme } : null,
            "test", _ => { }, _ => { }, owner: owner);
        try
        {
            Assert.Equal(expected, owner.ResolveDesktop(theme, document) is not null);
            Assert.Null(owner.ResolveDesktop("desktop:window.setTitleBarTheme", document));
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>Full profile clearing is independent of the legacy storage grant and never available remotely.</summary>
    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, true, false)]
    public async Task FullProfileClearingRequiresItsOwnLocalGrant(bool remote, bool legacyGrant, bool fullGrant, bool allowed)
    {
        const string clearAll = "desktop:storage.clearAll";
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test");
        if (legacyGrant) options.AllowDesktop(DesktopAccess.WebViewData);
        if (fullGrant) options.AllowFullWebViewDataClearing();
        if (remote) options.Navigate("https://example.invalid").AllowOrigin("https://example.invalid", clearAll);
        var owner = new Window(app, 1, options, null, null);
        var document = new Document(app.Services, app.Exports, remote ? new HashSet<string> { clearAll } : null,
            "test", _ => { }, _ => { }, owner: owner);
        try
        {
            Assert.Equal(allowed, owner.ResolveDesktop(clearAll, document) is not null);
            Assert.Equal(!remote && legacyGrant, owner.ResolveDesktop("desktop:storage.getProfile", document) is not null);
            Assert.Equal(!remote && legacyGrant, owner.ResolveDesktop("desktop:storage.clear", document) is not null);
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>Image decoding needs its own local permission plus read access for files.</summary>
    [Theory]
    [InlineData(false, false, FileRootAccess.Read, false, false)]
    [InlineData(false, true, FileRootAccess.Write, true, false)]
    [InlineData(false, true, FileRootAccess.Read, true, true)]
    [InlineData(true, true, FileRootAccess.Read, false, false)]
    public async Task ImageDecodingKeepsFileReadAndLocalOriginGrantsIndependent(bool remote, bool decode,
        FileRootAccess access, bool allowsBytes, bool allowsFile)
    {
        const string bytes = DesktopMethod.Prefix + DesktopMethod.ImageFromBytes;
        const string file = DesktopMethod.Prefix + DesktopMethod.ImageFromFile;
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("images").AllowFileRoot("fixtures", access);
        if (decode) options.AllowImageDecoding();
        if (remote) options.Navigate("https://example.invalid").AllowOrigin("https://example.invalid", bytes, file);
        var owner = new Window(app, 1, options, null, null);
        var document = new Document(app.Services, app.Exports, remote ? new HashSet<string> { bytes, file } : null,
            "images", _ => { }, _ => { }, owner: owner);
        try
        {
            Assert.Equal(allowsBytes, owner.ResolveDesktop(bytes, document) is not null);
            Assert.Equal(allowsFile, owner.ResolveDesktop(file, document) is not null);
            Assert.Null(owner.ResolveDesktop(DesktopMethod.Prefix + DesktopMethod.ImageFromRgba, document));
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>Mutable native decorations require their own local grant.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OnlyLocalWindowsCanOptInToChangingDecorations(bool remote, bool allowed)
    {
        const string decorate = "desktop:window.setDecorations";
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test").AllowWindowDecorations();
        if (remote) options.Navigate("https://example.invalid").AllowOrigin("https://example.invalid", decorate);
        var owner = new Window(app, 1, options, null, null);
        var grants = remote ? new HashSet<string> { decorate } : null;
        var document = new Document(app.Services, app.Exports, grants, "test", _ => { }, _ => { }, owner: owner);
        try
        {
            Assert.Equal(allowed, owner.ResolveDesktop(decorate, document) is not null);
            Assert.Null(owner.ResolveDesktop("desktop:window.getState", document));
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>Every reserved name stays forbidden by default and even under explicit remote origin grants.</summary>
    /// <param name="remote">Whether the caller is a remote page with every wire name listed in its grants.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedCallsReturnCorrelatedErrorsAndCannotSubscribe(bool remote)
    {
        await using var app = SharpiteApp.CreateBuilder()
            .RegisterOpener("viewer", NamedDesktopOpenerTests.ApplicationPath).Build();
        var options = new WindowOptions("viewer");
        var names = DesktopMethod.All.Select(method => method.WireName)
            .Concat(DesktopMethod.Events.Select(e => DesktopMethod.Prefix + e.Name)).ToHashSet(StringComparer.Ordinal);
        if (remote)
            options.Navigate("https://example.invalid").AllowDesktop(All).AllowStore("preferences").AllowHttp("https://api.example.invalid/")
                .AllowFileTransfers(FileTransferAccess.Upload | FileTransferAccess.Download)
                .AllowWebSocket("wss://api.example.invalid/")
                .AllowCommand("tool", ShellAccess.Execute | ShellAccess.Spawn | ShellAccess.Write | ShellAccess.Kill)
                .AllowDatabase("library", DatabaseAccess.Select | DatabaseAccess.Execute)
                .AllowOpenerPath(Path.GetTempPath(), OpenerAccess.Open | OpenerAccess.Reveal, includeDescendants: true)
                .AllowOpenerUrl("https://support.example.invalid/")
                .AllowOpenerPathWith("viewer", Path.GetTempPath(), includeDescendants: true)
                .AllowOpenerUrlWith("viewer", "https://support.example.invalid/")
                .AllowFileRoot("work", FileRootAccess.ReadWrite | FileRootAccess.Delete | FileRootAccess.Watch)
                .AllowFileAssets()
                .PersistPickedFileSelections()
                .AllowPickedFiles().AllowPickedFolders().AllowSaveFiles()
                .AllowOrigin("https://example.invalid", [.. names]);
        var owner = new Window(app, 1, options, null, null);
        var replies = new Queue<Envelope>();
        var document = new Document(app.Services, app.Exports, remote ? names : null, "viewer", _ => { },
            json => replies.Enqueue(JsonSerializer.Deserialize(json, BridgeJson.Default.Envelope)!), owner: owner);
        try
        {
            long id = 0;
            foreach (var route in names)
            {
                document.Receive(new("subscribe", route));
                Assert.False(document.Observes(route));
                document.Receive(new("invoke", route, ++id, JsonElement.Parse("[]")));
                var reply = Assert.Single(replies);
                Assert.Equal(("reply", route, id, "viewer", "forbidden"),
                    (reply.Kind, reply.Name, reply.Id, reply.DocumentId, reply.Error));
                Assert.Null(reply.Data);
                replies.Clear();
            }
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>Malformed invocations must be rejected before the host schedules any native work.</summary>
    [Fact]
    public async Task EveryMethodRejectsMissingExtraAndNonArrayArguments()
    {
        await using var app = SharpiteApp.CreateBuilder()
            .RegisterOpener("viewer", NamedDesktopOpenerTests.ApplicationPath).Build();
        var owner = new Window(app, 1, new WindowOptions("editor").AllowDesktop(All).AllowStore("preferences")
            .AllowWindowDecorations().AllowWindowInputChanges().AllowWindowWorkspaceChanges().AllowWindowTaskbarChanges()
            .AllowWindowEnabledChanges().AllowWindowContentProtectionChanges().AllowWindowCaptionButtonChanges()
            .AllowCursorPositionRead().AllowWindowCursorPositionChanges()
            .AllowWindowBottomPlacementChanges()
            .AllowWindowSimpleFullscreen()
            .AllowWindowShadowChanges().AllowWindowResizeDragging()
            .AllowWindowCursorGrab()
            .AllowWindowCursorIconChanges().AllowWindowCursorVisibilityChanges()
            .AllowMacTitleBarStyleChanges()
            .AllowMacWindowThemeRead()
            .AllowWindowFullscreenPlacement()
            .AllowFullWebViewDataClearing()
            .AllowNotificationPermissionChecks()
            .AllowTaskbarOverlayIcon("busy", "busy.ico")
            .AllowClipboardHtml().AllowSensitiveClipboardText().AllowClipboardImageRead().AllowClipboardImageWrite()
            .AllowImageDecoding()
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
            .AllowPickedFiles().AllowPickedFolders().AllowSaveFiles(), null, null);
        var replies = new List<Envelope>();
        var document = new Document(app.Services, app.Exports, null, "editor", _ => { },
            json => replies.Add(JsonSerializer.Deserialize(json, BridgeJson.Default.Envelope)!), owner: owner);
        try
        {
            var token = TestContext.Current.CancellationToken;
            long id = 0;
            foreach (var method in DesktopMethod.All.Where(method => !method.ClientOnly))
            {
                document.Receive(new("invoke", method.WireName, ++id, JsonElement.Parse("{}")));
                var reply = Assert.Single(replies);
                Assert.Equal((method.WireName, id, "invalid_call"), (reply.Name, reply.Id, reply.Error));
                replies.Clear();

                var export = Assert.IsType<Export>(owner.ResolveDesktop(method.WireName, document));
                foreach (var count in new[] { method.RequiredArity - 1, method.Arity + 1 }.Where(n => n >= 0))
                {
                    var args = JsonSerializer.SerializeToElement(new int[count]);
                    await Assert.ThrowsAsync<ArgumentException>(() => export.Invoke(app.Services, args, token).AsTask());
                }
            }
        }
        finally { await document.EndAsync(); }
    }
}
