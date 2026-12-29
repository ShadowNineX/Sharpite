using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(DesktopPaths))]
[JsonSerializable(typeof(FileDialogOptions))]
[JsonSerializable(typeof(FolderDialogOptions))]
[JsonSerializable(typeof(AppInfo))]
[JsonSerializable(typeof(OsInfo))]
[JsonSerializable(typeof(WindowSizeConstraints))]
[JsonSerializable(typeof(DisplayInfo[]))]
[JsonSerializable(typeof(DisplayInfo))]
[JsonSerializable(typeof(DesktopCursorPosition))]
[JsonSerializable(typeof(FileDragEvent))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, JsonElement>), TypeInfoPropertyName = "StoreEntries")]
[JsonSerializable(typeof(JsonStoreChange))]
[JsonSerializable(typeof(DesktopHttpRequest))]
[JsonSerializable(typeof(DesktopHttpHead))]
[JsonSerializable(typeof(DesktopFileTransferOptions))]
[JsonSerializable(typeof(DesktopFileTransferProgress))]
[JsonSerializable(typeof(DesktopFileTransferResult))]
[JsonSerializable(typeof(DesktopWebSocketRequest))]
[JsonSerializable(typeof(DesktopWebSocketOpened))]
[JsonSerializable(typeof(DesktopWebSocketClosed))]
[JsonSerializable(typeof(ShellStarted))]
[JsonSerializable(typeof(ShellExited))]
[JsonSerializable(typeof(FrontendLogOptions))]
[JsonSerializable(typeof(DesktopLogEntry))]
[JsonSerializable(typeof(DesktopUpdateRelease))]
[JsonSerializable(typeof(DesktopUpdateProgress))]
[JsonSerializable(typeof(FileRootEntry))]
[JsonSerializable(typeof(FileRootEntry[]))]
[JsonSerializable(typeof(FileOpenOptions))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(FileRootChange))]
[JsonSerializable(typeof(FileWatchOptions))]
[JsonSerializable(typeof(ScopedFolderDialogOptions))]
[JsonSerializable(typeof(PickedFile))]
[JsonSerializable(typeof(PickedFile[]))]
[JsonSerializable(typeof(SavedFileSelection))]
[JsonSerializable(typeof(RememberedSelection[]))]
internal partial class DesktopJson : JsonSerializerContext;

public sealed partial class Window
{
    private static readonly Dictionary<string, DesktopMethod> DesktopMethods =
        DesktopMethod.All.Where(method => !method.ClientOnly)
            .ToDictionary(method => method.WireName, StringComparer.Ordinal);

    private bool IsLocalDesktopPage => Options.Remote is null && !Options.DisplayOnly && !PageJavaScriptDisabled;

    internal bool Permits(DesktopAccess capability) => IsLocalDesktopPage &&
        capability != DesktopAccess.None && (Options.Access & capability) == capability;

    internal bool PermitsEvent(string name) => DesktopMethod.Events.Any(e =>
        name == DesktopMethod.Prefix + e.Name && PermitsRoute(e.Name[..e.Name.IndexOf('.')], e.Name));

    private bool PermitsRoute(string group, string name) => group switch
    {
        "stores" => IsLocalDesktopPage && (name == "stores.changed"
            ? Options.StoreGrants.Values.Any(access => (access & JsonStoreAccess.Read) != 0)
            : Options.StoreGrants.Count > 0),
        "clipboard" when name == "clipboard.writeHtml" => IsLocalDesktopPage && Options.ClipboardHtml,
        "clipboard" when name == "clipboard.writeSensitiveText" => IsLocalDesktopPage && Options.ClipboardSensitiveText,
        "clipboard" when name == DesktopMethod.ClipboardImageRead => IsLocalDesktopPage && Options.ClipboardImageRead,
        "clipboard" when name is DesktopMethod.ClipboardImageBegin
            or DesktopMethod.ClipboardImageChunk or DesktopMethod.ClipboardImageAbort => IsLocalDesktopPage && Options.ClipboardImageWrite,
        "image" => IsLocalDesktopPage && Options.ImageDecoding,
        "files" when name == DesktopMethod.FileDragChanged =>
            IsLocalDesktopPage && Options.Drops && Options.FileDragEvents && Options.FileDragAccess,
        "window" when name == "window.setDecorations" => IsLocalDesktopPage && Options.WindowDecorations,
        "window" when name == "window.setMacTitleBarStyle" => IsLocalDesktopPage && Options.MacTitleBarStyleChanges,
        "window" when name == "window.getMacEffectiveTheme" => IsLocalDesktopPage && Options.MacWindowThemeRead,
        "window" when name is "window.getShadow" or "window.setShadow" => IsLocalDesktopPage && Options.WindowShadowChanges,
        "window" when name == "window.startResizeDragging" => IsLocalDesktopPage && Options.WindowResizeDragging,
        "window" when name is "window.setIgnoreCursorEvents" or "window.setFocusable" =>
            IsLocalDesktopPage && Options.WindowInputChanges,
        "window" when name == "window.setVisibleOnAllWorkspaces" =>
            IsLocalDesktopPage && Options.WindowWorkspaceChanges,
        "window" when name == "window.setTaskbarVisible" =>
            IsLocalDesktopPage && Options.WindowTaskbarChanges,
        "window" when name is "window.getInputEnabled" or "window.setInputEnabled" =>
            IsLocalDesktopPage && Options.WindowEnabledChanges,
        "window" when name == "window.getCursorPosition" => IsLocalDesktopPage && Options.CursorPositionRead,
        "window" when name == "window.setCursorPosition" => IsLocalDesktopPage && Options.WindowCursorMoves,
        "window" when name == "window.setCursorGrab" => IsLocalDesktopPage && Options.WindowCursorGrab,
        "window" when name == "window.setCursorIcon" => IsLocalDesktopPage && Options.WindowCursorIconChanges,
        "window" when name == "window.setCursorVisible" => IsLocalDesktopPage && Options.WindowCursorVisibilityChanges,
        "window" when name is "window.getContentProtected" or "window.setContentProtected" =>
            IsLocalDesktopPage && Options.WindowContentProtectionChanges,
        "window" when name is "window.getMinimizable" or "window.setMinimizable" or
            "window.getMaximizable" or "window.setMaximizable" or "window.getClosable" or "window.setClosable" =>
            IsLocalDesktopPage && Options.WindowCaptionButtonChanges,
        "window" when name is "window.getAlwaysOnBottom" or "window.setAlwaysOnBottom" =>
            IsLocalDesktopPage && Options.WindowBottomPlacementChanges,
        "window" when name == "window.setSimpleFullscreen" =>
            IsLocalDesktopPage && Options.WindowSimpleFullscreen,
        "window" when name == "window.setFullscreenOnMonitor" =>
            IsLocalDesktopPage && Options.WindowFullscreenPlacement,
        "notifications" when name is "notifications.getPermission" or "notifications.requestPermission" =>
            IsLocalDesktopPage && Options.NotificationPermissionChecks,
        "taskbar" when name == "taskbar.setOverlayIcon" =>
            IsLocalDesktopPage && Options.TaskbarOverlayIcons.Count != 0,
        "storage" when name == "storage.clearAll" =>
            IsLocalDesktopPage && Options.FullWebViewDataClearing,
        _ => Permits(Capability(group, name))
    };

    private static DesktopAccess Capability(string group, string name) => group switch
        {
            "app" when name is "app.getInfo" or "app.getFrameworkVersion" => DesktopAccess.AppInfo,
            "app" when name is "app.show" or "app.hide" or "app.quit" => DesktopAccess.AppLifecycle,
            "app" when name == "app.exit" => DesktopAccess.AppExit,
            "app" when name == "app.restart" => DesktopAccess.AppRestart,
            "os" when name == "os.getInfo" => DesktopAccess.OsInfo,
            "os" when name == "os.getHostName" => DesktopAccess.HostName,
            "windows" => DesktopAccess.WindowManagement,
            "paths" => DesktopAccess.Paths,
            "screen" => DesktopAccess.Displays,
            "window" => DesktopAccess.Window,
            "webView" => DesktopAccess.WebView,
            "dialogs" => DesktopAccess.Dialogs,
            "clipboard" when name == "clipboard.readText" => DesktopAccess.ClipboardRead,
            "clipboard" => DesktopAccess.ClipboardWrite,
            "browser" => DesktopAccess.Browser,
            "log" when name == "log.entry" => DesktopAccess.LogRead,
            "log" => DesktopAccess.LogWrite,
            "updater" when name is "updater.isAvailable" or "updater.check" => DesktopAccess.UpdaterCheck,
            "updater" => DesktopAccess.UpdaterInstall,
            "notifications" => DesktopAccess.Notifications,
            "theme" => DesktopAccess.Theme,
            "files" => DesktopAccess.FileDrops,
            "activation" => DesktopAccess.Activation,
            "shortcuts" => DesktopAccess.Shortcuts,
            "menus" => DesktopAccess.Menus,
            "taskbar" => DesktopAccess.Taskbar,
            "appActions" => DesktopAccess.AppActions,
            "settings" => DesktopAccess.Settings,
            "storage" => DesktopAccess.WebViewData,
            "devTools" => DesktopAccess.DevTools,
            "startup" => DesktopAccess.Startup,
            "windowState" => DesktopAccess.WindowState,
            _ => DesktopAccess.None
        };

    internal Export? ResolveDesktop(string name, Document sender)
    {
        if (!DesktopMethods.TryGetValue(name, out var method)) return null;
        if (method.Name == DesktopMethod.HttpFetch) return PermitsHttp ? ResolveHttp(method, sender) : null;
        if (method.Name is DesktopMethod.FileUpload or DesktopMethod.FileDownload) return ResolveFileTransfer(method, sender);
        if (method.Group == "webSocket") return PermitsWebSocket ? ResolveWebSocket(method, sender) : null;
        if (method.Group == "shell") return ResolveShell(method, sender);
        if (method.Group == "sql") return ResolveDatabase(method, sender);
        if (method.Group == "opener") return ResolveOpener(method, sender);
        if (method.Name is DesktopMethod.RestoreSelections or DesktopMethod.ForgetSelection) return ResolvePersistedScopes(method, sender);
        if (method.Group == "fs") return ResolveFiles(method, sender);
        if (!PermitsRoute(method.Group, method.Name)) return null;
        if (method.Name is DesktopMethod.ClipboardImageRead or DesktopMethod.ClipboardImageBegin or
            DesktopMethod.ClipboardImageChunk or DesktopMethod.ClipboardImageAbort) return ResolveClipboardImage(method, sender);
        if (method.Group == "image") return ResolveImage(method, sender);
        if (method.IsScopedPicker) return ResolveFilePicker(method, sender);
        if (method.Group == "log") return ResolveLog(method, sender);
        if (method.Group == "updater") return ResolveUpdater(method, sender);
        return new(null, true, (services, args, token) => Invoke(services, args, null, token)) { InvokeOptional = Invoke };

        async ValueTask<JsonElement> Invoke(IServiceProvider _, JsonElement args, string? omitted, CancellationToken token)
        {
            int count = method.SuppliedCount(args.GetArrayLength(), omitted);
            var result = await app.OnUiAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (document != sender || !PermitsRoute(method.Group, method.Name)) throw new OperationCanceledException();
                if (method.Name is DesktopMethod.ShortcutRegister or DesktopMethod.ShortcutRegisterMany)
                    return RegisterShortcuts(args, token);
                if (method.Name is "notifications.getPermission" or "notifications.requestPermission")
                    return ReadNotificationPermission(token);
                if (method.Name == "storage.clearAll") return ClearAllStorage(token);
                return ValueTask.FromResult(method.Group == "stores"
                    ? ExecuteStore(method.Name, args, count)
                    : Execute(method.Name, args, count, sender));
            }).ConfigureAwait(false);
            return await result.ConfigureAwait(false);
        }

        async ValueTask<JsonElement> ClearAllStorage(CancellationToken token)
        {
            await ClearAllWebViewDataAsync().WaitAsync(token).ConfigureAwait(false);
            return JsonElement.Parse("null");
        }

        async ValueTask<JsonElement> RegisterShortcuts(JsonElement args, CancellationToken token)
        {
            string[] accelerators = method.Name == DesktopMethod.ShortcutRegister
                ? [DesktopInput.Text(args[0].GetString() ?? throw new ArgumentException("Expected text."))]
                : ReadShortcutBatch(args[0]);
            await app.RegisterShortcutsOnUi(accelerators, key => sender.DesktopEvent("desktop:shortcuts.pressed", key), sender,
                key => sender.DesktopEvent("desktop:shortcuts.released", key), token).ConfigureAwait(false);
            return JsonElement.Parse("null");
        }

        async ValueTask<JsonElement> ReadNotificationPermission(CancellationToken token)
        {
            // Windows requestPermission checks the current settings without opening a prompt.
            var status = Native.Windows
                ? await app.Notifications.GetPermissionAsync().WaitAsync(token).ConfigureAwait(false)
                : DesktopNotificationStatus.Unsupported;
            var value = status switch
            {
                DesktopNotificationStatus.Allowed => "allowed",
                DesktopNotificationStatus.Denied => "denied",
                DesktopNotificationStatus.Undetermined => "undetermined",
                DesktopNotificationStatus.Unavailable => "unavailable",
                DesktopNotificationStatus.Unsupported => "unsupported",
                _ => "failed"
            };
            return JsonSerializer.SerializeToElement(value, BridgeJson.Default.String);
        }
    }

    internal static WindowAttention? ParseAttention(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString() switch
        {
            "critical" => WindowAttention.Critical,
            "informational" => WindowAttention.Informational,
            _ => throw new ArgumentException("Unknown window attention level.")
        },
        _ => throw new ArgumentException("Unknown window attention level.")
    };

    private JsonElement Execute(string method, JsonElement args, int count, Document sender)
    {
        string Text(int index = 0) => DesktopInput.Text(args[index].GetString() ?? throw new ArgumentException("Expected text."));
        int Number(int index = 0) => args[index].GetInt32();
        bool Flag() => args[0].GetBoolean();
        FileDialogOptions? FileOptions(int index = 0) => count <= index ? null
            : args[index].Deserialize(DesktopJson.Default.FileDialogOptions);
        DialogMessageKind Severity() => Text(2) switch
        {
            "info" => DialogMessageKind.Info,
            "warning" => DialogMessageKind.Warning,
            "error" => DialogMessageKind.Error,
            _ => throw new ArgumentException("Unknown message dialog severity.")
        };
        static JsonElement Boolean(bool value) => JsonSerializer.SerializeToElement(value, BridgeJson.Default.Boolean);
        static JsonElement OptionalBoolean(bool? value) => value is { } state ? Boolean(state) : JsonElement.Parse("null");
        static JsonElement StringResult(string? value) => value is null ? JsonElement.Parse("null")
            : JsonSerializer.SerializeToElement(value, BridgeJson.Default.String);

        switch (method)
        {
            case "app.getInfo": return JsonSerializer.SerializeToElement(app.Info, DesktopJson.Default.AppInfo);
            case "app.getFrameworkVersion": return StringResult(SharpiteApp.FrameworkVersion);
            case "app.show": app.Show(); break;
            case "app.hide": app.Hide(); break;
            case "app.quit": app.Quit(); break;
            case "app.exit": app.RequestExit(count == 0 ? 0 : Number()); break;
            case "app.restart": app.RequestRestart(); break;
            case "os.getInfo": return JsonSerializer.SerializeToElement(app.OsInfo, DesktopJson.Default.OsInfo);
            case "os.getHostName": return StringResult(OsInfo.GetHostName());
            case "windows.list": return JsonSerializer.SerializeToElement(app.ListWindowNames(), BridgeJson.Default.StringArray);
            case "windows.open": app.OpenLocalWindow(Text(), Text(1), Text(2), Number(3), Number(4)); break;
            case "windows.focus": return Boolean(app.FocusWindow(Text()));
            case "windows.close": return Boolean(app.CloseWindow(Text()));
            case "paths.get": return JsonSerializer.SerializeToElement(app.Paths, DesktopJson.Default.DesktopPaths);
            case "paths.resolveResource": return StringResult(app.ResolveResource(Text()));
            case "paths.resolveSidecar": return StringResult(app.ResolveSidecar(Text()));
            case "paths.resolve":
                return StringResult(DesktopPath.Resolve(count == 1 ? Environment.CurrentDirectory : Text(1), ReadPathParts(args[0])));
            case "paths.join": return StringResult(DesktopPath.Join(ReadPathParts(args[0])));
            case "paths.normalize": return StringResult(DesktopPath.Normalize(Text()));
            case "paths.dirname": return StringResult(DesktopPath.GetDirectoryName(Text()));
            case "paths.extname": return StringResult(DesktopPath.GetExtension(Text()));
            case "paths.basename": return StringResult(DesktopPath.GetFileName(Text(), count == 1 ? null : Text(1)));
            case "paths.isAbsolute": return Boolean(DesktopPath.IsAbsolute(Text()));
            case "paths.separator": return StringResult(DesktopPath.Separator);
            case "paths.delimiter": return StringResult(DesktopPath.Delimiter);
            case "screen.getDisplays": return JsonSerializer.SerializeToElement(Native.Displays(Id), DesktopJson.Default.DisplayInfoArray);
            case "screen.getDisplayAt": return DisplayAt(Number(), Number(1)) is { } display
                ? JsonSerializer.SerializeToElement(display, DesktopJson.Default.DisplayInfo)
                : JsonElement.Parse("null");
            case "window.getState": return JsonSerializer.SerializeToElement(Inspect(), BridgeJson.Default.WindowState);
            case "window.getMacEffectiveTheme": return StringResult(ReadMacEffectiveTheme() switch
            {
                SystemTheme.Light => "light",
                SystemTheme.Dark => "dark",
                SystemTheme.Unknown => "unknown",
                _ => null
            });
            case "window.setTitle": SetTitle(Text()); break;
            case "window.setSize": SetSize(Number(), Number(1)); break;
            case "window.setMinSize": SetMinSize(Number(), Number(1)); break;
            case "window.setMaxSize": SetMaxSize(Number(), Number(1)); break;
            case "window.setSizeConstraints":
                SetSizeConstraints(count == 0 || args[0].ValueKind == JsonValueKind.Null ? null
                    : args[0].Deserialize(DesktopJson.Default.WindowSizeConstraints));
                break;
            case "window.setPosition": SetPosition(Number(), Number(1)); break;
            case "window.center": Center(); break;
            case "window.place":
                var name = Text();
                if (!Enum.TryParse<WindowAnchor>(name, true, out var anchor) || !Enum.IsDefined(anchor) ||
                    !string.Equals(anchor.ToString(), name, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Unknown window placement anchor.");
                return Boolean(Place(anchor, count < 2 || args[1].GetBoolean()));
            case "window.focus": Focus(); break;
            case "window.show": Show(); break;
            case "window.hide": Hide(); break;
            case "window.minimize": Minimize(); break;
            case "window.maximize": Maximize(); break;
            case "window.restore": Restore(); break;
            case "window.toggleMaximize": ToggleMaximize(); break;
            case "window.close": Close(); break;
            case "window.setAlwaysOnTop": SetAlwaysOnTop(Flag()); break;
            case "window.getAlwaysOnBottom": return OptionalBoolean(ReadAlwaysOnBottom());
            case "window.setAlwaysOnBottom": return Boolean(ApplyAlwaysOnBottom(Flag()));
            case "window.setResizable": SetResizable(Flag()); break;
            case "window.startResizeDragging": return Boolean(StartResizeDragging(ParseResizeEdge(Text())));
            case "window.getShadow": return OptionalBoolean(ReadShadow());
            case "window.setShadow": return Boolean(ApplyShadow(Flag()));
            case "window.setFullscreen": SetFullscreen(Flag()); break;
            case "window.setSimpleFullscreen": return Boolean(ApplySimpleFullscreen(Flag()));
            case "window.setFullscreenOnMonitor": return Boolean(ApplyFullscreenOnMonitor(Number(), Number(1)));
            case "window.setDecorations": SetDecorations(Flag()); break;
            case "window.setIgnoreCursorEvents": SetIgnoreCursorEvents(Flag()); break;
            case "window.setFocusable": SetFocusable(Flag()); break;
            case "window.setVisibleOnAllWorkspaces": return Boolean(ApplyWorkspaceVisibility(Flag()));
            case "window.setTaskbarVisible": return Boolean(ApplyTaskbarVisibility(Flag()));
            case "window.getInputEnabled": return OptionalBoolean(ReadInputEnabled());
            case "window.setInputEnabled": return Boolean(ApplyInputEnabled(Flag()));
            case "window.getCursorPosition": return ReadCursorPosition() is { } cursor
                ? JsonSerializer.SerializeToElement(cursor, DesktopJson.Default.DesktopCursorPosition)
                : JsonElement.Parse("null");
            case "window.setCursorPosition": return Boolean(ApplyCursorPosition(args[0].GetDouble(), args[1].GetDouble()));
            case "window.setCursorGrab": return Boolean(ApplyCursorGrab(Flag(), sender));
            case "window.setCursorIcon": return Boolean(ApplyCursorIcon(args[0].ValueKind == JsonValueKind.Null ? null : Text(), sender));
            case "window.setCursorVisible": return Boolean(ApplyCursorVisibility(Flag(), sender));
            case "window.getContentProtected": return OptionalBoolean(ReadContentProtected());
            case "window.setContentProtected": return Boolean(ApplyContentProtected(Flag()));
            case "window.getMinimizable": return OptionalBoolean(ReadCaptionButton(CaptionButton.Minimize));
            case "window.setMinimizable": return Boolean(ApplyCaptionButton(CaptionButton.Minimize, Flag()));
            case "window.getMaximizable": return OptionalBoolean(ReadCaptionButton(CaptionButton.Maximize));
            case "window.setMaximizable": return Boolean(ApplyCaptionButton(CaptionButton.Maximize, Flag()));
            case "window.getClosable": return OptionalBoolean(ReadCaptionButton(CaptionButton.Close));
            case "window.setClosable": return Boolean(ApplyCaptionButton(CaptionButton.Close, Flag()));
            case "window.toggleFullscreen": ToggleFullscreen(); break;
            case "webView.setZoom": SetZoom(Number()); break;
            case "webView.zoomIn": ZoomIn(); break;
            case "webView.zoomOut": ZoomOut(); break;
            case "webView.resetZoom": ResetZoom(); break;
            case "webView.goBack": GoBack(); break;
            case "webView.goForward": GoForward(); break;
            case "webView.reload": Reload(); break;
            case "webView.print": Print(); break;
            case "dialogs.alert":
                if (count < 3) Native.sp_alert(Id, Text(), Text(1));
                else Native.MessageWithSeverity(Id, Text(), Text(1), false, Severity());
                break;
            case "dialogs.confirm":
                return Boolean(count < 3 ? Native.Dialog(Id, DialogKind.Confirm, Text(), Text(1)).Length != 0
                    : Native.MessageWithSeverity(Id, Text(), Text(1), true, Severity()));
            case "dialogs.pickFile": return StringResult(Native.Dialog(Id, DialogKind.OpenFile, "Open file", "", FileOptions()).SingleOrDefault());
            case "dialogs.pickFiles":
                return JsonSerializer.SerializeToElement(Native.Dialog(Id, DialogKind.OpenFiles, "Open files", "", FileOptions()),
                    BridgeJson.Default.StringArray);
            case "dialogs.pickFolder":
                var folder = count == 0 ? null : args[0].Deserialize(DesktopJson.Default.FolderDialogOptions);
                return StringResult(Native.Dialog(Id, DialogKind.OpenFolder, "Choose a folder", "", folder).SingleOrDefault());
            case "dialogs.pickFolders":
                var folders = count == 0 ? null : args[0].Deserialize(DesktopJson.Default.FolderDialogOptions);
                return JsonSerializer.SerializeToElement(Native.Dialog(Id, DialogKind.OpenFolders, "Choose folders", "", folders),
                    BridgeJson.Default.StringArray);
            case "dialogs.saveFile": return StringResult(Native.Dialog(Id, DialogKind.SaveFile, "Save file",
                DesktopInput.FileName(Text()), FileOptions(1)).SingleOrDefault());
            case "clipboard.readText": return StringResult(SharpiteApp.ReadClipboard());
            case "clipboard.writeText": SharpiteApp.WriteClipboard(Text()); break;
            case "clipboard.writeHtml": SharpiteApp.WriteClipboardHtml(Text(), count == 2 ? args[1].GetString() : null); break;
            case "clipboard.writeSensitiveText": SharpiteApp.WriteSensitiveClipboardText(Text()); break;
            case "clipboard.clear": SharpiteApp.WriteClipboard(null); break;
            case "browser.openUrl": SharpiteApp.OpenBrowser(Text()); break;
            case "notifications.send":
                return StringResult(app.SubmitNotification(Text(), Text(1)) switch
                {
                    NotificationResult.Submitted => "submitted",
                    NotificationResult.BannerMayBeHidden => "bannerMayBeHidden",
                    _ => "unavailable"
                });
            case "theme.get": return StringResult(Native.sp_theme() switch { 1 => "dark", 0 => "light", _ => "unknown" });
            case "files.acceptsDrops": return Boolean(Options.Drops);
            case "activation.getInitialArguments":
                return JsonSerializer.SerializeToElement(app.GetInitialArguments(), BridgeJson.Default.StringArray);
            case "activation.getInitialDeepLinks":
                return JsonSerializer.SerializeToElement(app.GetInitialDeepLinks(), BridgeJson.Default.StringArray);
            case "activation.getInitialFiles":
                return JsonSerializer.SerializeToElement(app.GetInitialFiles(), BridgeJson.Default.StringArray);
            case "shortcuts.unregister": return Boolean(app.UnregisterShortcut(Text(), sender));
            case "shortcuts.isRegistered": return Boolean(app.IsShortcutRegistered(Text(), sender));
            case "shortcuts.unregisterMany":
            case "shortcuts.unregisterAll":
                var released = app.UnregisterShortcuts(method == "shortcuts.unregisterMany" ? ReadShortcutBatch(args[0]) : null, sender);
                return JsonSerializer.SerializeToElement(released, DesktopJson.Default.Int32);
            case "shortcuts.list":
                return JsonSerializer.SerializeToElement(app.GetRegisteredShortcuts(sender), BridgeJson.Default.StringArray);
            case "menus.popup":
                ShowContextMenu(MenuBuilder.FromJson(args[0], id => sender.DesktopEvent("desktop:menus.selected", id)));
                break;
            case "taskbar.setProgress":
                var percent = Number();
                var progress = count == 1 ? Feature.Progress : ProgressFeature(percent, Text(1) switch
                {
                    "normal" => TaskbarProgressState.Normal,
                    "paused" => TaskbarProgressState.Paused,
                    "error" => TaskbarProgressState.Error,
                    _ => throw new ArgumentException("Unknown taskbar progress state.")
                });
                Extra(progress, percent);
                break;
            case "taskbar.setIndeterminateProgress": Extra(Feature.Progress, -2); break;
            case "taskbar.clearProgress": Extra(Feature.Progress, -1); break;
            case "taskbar.setBadge": Extra(Feature.Badge, text: Text()); break;
            case "taskbar.setOverlayIcon":
                return Boolean(ApplyNamedTaskbarOverlayIcon(args[0].ValueKind == JsonValueKind.Null ? null : Text()));
            case "taskbar.flash": Extra(Feature.Flash, Flag() ? 1 : 0); break;
            case "taskbar.requestUserAttention":
                return Boolean(ApplyUserAttention(ParseAttention(args[0])));
            case "appActions.list":
                return JsonSerializer.SerializeToElement(app.GetAppActions(), BridgeJson.Default.StringArray);
            case "appActions.getInitial": return StringResult(app.InitialAppAction);
            case "appActions.setVisible":
                if (args[0].GetArrayLength() > 10) throw new ArgumentException("Too many task IDs.");
                app.SetVisibleAppActions(args[0].EnumerateArray().Select(id => id.GetString()
                    ?? throw new ArgumentException("Expected a task ID.")).ToArray());
                break;
            case "settings.read": return app.Settings.ReadJson(Text()) ?? JsonElement.Parse("null");
            case "settings.write": app.Settings.WriteJson(Text(), args[1]); break;
            case "settings.remove": return Boolean(app.Settings.Remove(Text()));
            case "settings.clear": app.Settings.Clear(); break;
            case "window.setTitleBarTheme":
                Extra(Feature.TitleBarTheme, (int)(Text() switch
                {
                    "system" => TitleBarTheme.System,
                    "light" => TitleBarTheme.Light,
                    "dark" => TitleBarTheme.Dark,
                    _ => throw new ArgumentException("Unknown title bar theme.")
                }));
                break;
            case "window.setMacTitleBarStyle":
                return Boolean(ApplyMacTitleBarStyleFromPage(Text() switch
                {
                    "visible" => MacTitleBarStyle.Visible,
                    "transparent" => MacTitleBarStyle.Transparent,
                    "overlay" => MacTitleBarStyle.Overlay,
                    "hidden" => MacTitleBarStyle.Hidden,
                    "hiddenInset" => MacTitleBarStyle.HiddenInset,
                    "hiddenInsetUnified" => MacTitleBarStyle.HiddenInsetUnified,
                    _ => throw new ArgumentException("Unknown macOS title-bar style.")
                }, count < 2 ? null : args[1]));
            case "window.setBackdrop":
                Extra(Feature.Backdrop, Text() switch
                {
                    "none" => 0, "blur" => 1, "mica" => 2, "acrylic" => 3,
                    _ => throw new ArgumentException("Unknown backdrop.")
                });
                break;
            case "storage.getProfile": return StringResult(Profile);
            case "storage.clear":
                Extra(Feature.ClearData, Text() switch
                {
                    "cache" => 1, "cookies" => 2, "both" => 3,
                    _ => throw new ArgumentException("Unknown webview data selection.")
                });
                break;
            case "devTools.open": Extra(Feature.DevTools, 1); break;
            case "startup.isEnabled": return Boolean(app.Startup(-1));
            case "startup.setEnabled": return Boolean(app.Startup(Flag() ? 1 : 0));
            case "windowState.save": SavePlacement(); break;
            case "windowState.restore": return Boolean(RestorePlacement(Options.RememberedParts) != WindowStateParts.None);
            case "windowState.reset": ResetPlacement(); break;
            case "notifications.show":
                if (app.SubmitNotification(Text(), Text(1)) == NotificationResult.Unavailable)
                    throw new PlatformNotSupportedException("The desktop notification service is unavailable.");
                break;
            default: throw new InvalidOperationException("Unknown desktop operation.");
        }
        return JsonElement.Parse("null");
    }

    private static string[] ReadPathParts(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > DesktopPathText.MaxParts)
            throw new ArgumentException($"Expected an array of up to {DesktopPathText.MaxParts} path strings.");
        var paths = new string[value.GetArrayLength()];
        int length = 0, index = 0;
        foreach (var part in value.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.String)
                throw new ArgumentException("Expected a path string.");
            var path = part.GetString()!;
            if (path.Length > DesktopPathText.MaxCharacters - length)
                throw new ArgumentException("Paths exceed the text length limit.");
            paths[index++] = path;
            length += path.Length;
        }
        return paths;
    }

    private static string[] ReadShortcutBatch(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > SharpiteApp.MaxShortcuts)
            throw new ArgumentException($"Expected an array of up to {SharpiteApp.MaxShortcuts} accelerators.");
        return value.EnumerateArray().Select(accelerator => accelerator.ValueKind == JsonValueKind.String
            ? DesktopInput.Text(accelerator.GetString()!)
            : throw new ArgumentException("Expected an accelerator.")).ToArray();
    }
}
