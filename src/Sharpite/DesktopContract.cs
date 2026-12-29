namespace Sharpite;

// Compiled into both the host and the binding generator. A colon separates
// this private namespace from valid application method and event names.
internal sealed record DesktopMethod(string Name, string Parameters = "", string Result = "void", int? WireArity = null,
    bool ClientVisible = true, int BinaryIndex = -1, bool Stream = false, bool ClientOnly = false)
{
    internal const string Prefix = "desktop:";
    internal const string HttpFetch = "http.fetch";
    internal const string FileUpload = "http.uploadFile";
    internal const string FileDownload = "http.downloadFile";
    internal const string WebSocketConnect = "webSocket.connect";
    internal const string FileWatch = "fs.watch";
    internal const string FileOpen = "fs.open";
    internal const string ShellExecute = "shell.execute";
    internal const string ShellSpawn = "shell.spawn";
    internal const string SqlSelect = "sql.select";
    internal const string SqlExecute = "sql.execute";
    internal const string SqlExecuteWithResult = "sql.executeWithResult";
    internal const string ShortcutRegister = "shortcuts.register";
    internal const string ShortcutRegisterMany = "shortcuts.registerMany";
    internal const string PickFileWithAccess = "dialogs.pickFileWithAccess";
    internal const string PickFilesWithAccess = "dialogs.pickFilesWithAccess";
    internal const string PickFolderWithAccess = "dialogs.pickFolderWithAccess";
    internal const string PickFoldersWithAccess = "dialogs.pickFoldersWithAccess";
    internal const string SaveFileWithAccess = "dialogs.saveFileWithAccess";
    internal const string RestoreSelections = "fs.restoreSelections";
    internal const string ForgetSelection = "fs.forgetSelection";
    internal const string Changed = Prefix + "window.changed";
    internal const string LogEntry = Prefix + "log.entry";
    internal const string FileDragChanged = "files.dragChanged";
    internal static readonly string[] CursorIconNames =
    [
        "default", "crosshair", "pointer", "move", "text", "wait", "help", "progress", "not-allowed",
        "context-menu", "cell", "vertical-text", "alias", "copy", "no-drop", "grab", "grabbing", "all-scroll",
        "zoom-in", "zoom-out", "e-resize", "n-resize", "ne-resize", "nw-resize", "s-resize", "se-resize",
        "sw-resize", "w-resize", "ew-resize", "ns-resize", "nesw-resize", "nwse-resize", "col-resize", "row-resize"
    ];
    internal const string UpdateDownload = "updater.download";
    internal const string ClipboardImageRead = "clipboard.readImage";
    internal const string ClipboardImageWrite = "clipboard.writeImage";
    internal const string ClipboardImageBegin = "clipboard.beginImageWrite";
    internal const string ClipboardImageChunk = "clipboard.writeImageChunk";
    internal const string ClipboardImageAbort = "clipboard.abortImageWrite";
    internal const string ImageFromBytes = "image.fromBytes";
    internal const string ImageFromFile = "image.fromFile";
    internal const string ImageFromRgba = "image.fromRgba";
    internal const string UpdateProgress = Prefix + "updater.progress";
    internal string Group { get; } = Name[..Name.IndexOf('.')];
    internal bool IsScopedPicker => Name is PickFileWithAccess or PickFilesWithAccess or PickFolderWithAccess or
        PickFoldersWithAccess or SaveFileWithAccess;
    internal string WireName { get; } = Prefix + Name;
    internal int Arity { get; } = WireArity ?? (Parameters.Length == 0 ? 0 : Parameters.Count(c => c == ',') + 1);
    internal int RequiredArity => WireArity is null && Parameters.Contains("?:", StringComparison.Ordinal) ? Arity - 1 : Arity;

    // Desktop methods have at most one optional argument, always in the last position.
    internal int SuppliedCount(int count, string? omitted)
    {
        if (count < RequiredArity || count > Arity || omitted is not null &&
            (omitted.Length != count || omitted.AsSpan(0, RequiredArity).Contains('1')))
            throw new ArgumentException("Invalid desktop arguments.");
        return omitted is { Length: > 0 } && omitted[^1] == '1' ? count - 1 : count;
    }

    internal static readonly (string Name, string Callback, string Type)[] Events =
    [
        ("window.changed", "onChanged", "WindowState"),
        ("theme.changed", "onChanged", "SystemTheme"),
        ("files.dropped", "onDropped", "string"),
        (FileDragChanged, "onDragChanged", "FileDragEvent"),
        ("shortcuts.pressed", "onPressed", "string"),
        ("shortcuts.released", "onReleased", "string"),
        ("menus.selected", "onSelected", "string"),
        ("appActions.invoked", "onInvoked", "string"),
        ("log.entry", "onEntry", "DesktopLogEntry"),
        ("updater.progress", "onProgress", "DesktopUpdateProgress"),
        ("stores.changed", "onChanged", "{ readonly store: string; readonly updated: Readonly<Record<string, SettingValue>>; readonly removed: readonly string[] }"),
        ("activation.activated", "onActivated", "string[]"),
        ("activation.deepLink", "onDeepLink", "string"),
        ("activation.fileOpened", "onFileOpened", "string")
    ];

    internal static readonly DesktopMethod[] All =
    [
        new("app.getInfo", Result: "AppInfo"),
        new("app.getFrameworkVersion", Result: "string"),
        new("app.show"), new("app.hide"), new("app.quit"), new("app.exit", "code?: number"), new("app.restart"),
        new(ShellExecute, "name: string, options?: ShellOptions", "ShellOutput", WireArity: 2),
        new(ShellSpawn, "name: string, options?: ShellOptions", "HostProcess", WireArity: 2),
        new("shell.write", "id: string, bytes: ArrayBuffer | ArrayBufferView", ClientVisible: false, BinaryIndex: 1),
        new("shell.closeInput", "id: string", ClientVisible: false),
        new("shell.kill", "id: string", ClientVisible: false),
        new(SqlSelect, "database: string, statement: string, parameters?: Readonly<Record<string, DatabaseValue>>, signal?: globalThis.AbortSignal",
            "readonly DatabaseRow[]", WireArity: 3),
        new(SqlExecute, "database: string, statement: string, parameters?: Readonly<Record<string, DatabaseValue>>, signal?: globalThis.AbortSignal",
            "number", WireArity: 3),
        new(SqlExecuteWithResult, "database: string, statement: string, parameters?: Readonly<Record<string, DatabaseValue>>, signal?: globalThis.AbortSignal",
            "DatabaseExecuteResult", WireArity: 3),
        new("os.getInfo", Result: "OsInfo"),
        new("os.getHostName", Result: "string | null"),
        new("windows.list", Result: "string[]"),
        new("windows.open", "name: string, page: string, title: string, width: number, height: number"),
        new("windows.focus", "name: string", "boolean"),
        new("windows.close", "name: string", "boolean"),
        new("paths.get", Result: "DesktopPaths"),
        new("paths.resolveResource", "path: string", "string"),
        new("paths.resolveSidecar", "name: string", "string"),
        new("paths.resolve", "paths: readonly string[], basePath?: string", "string"),
        new("paths.join", "paths: readonly string[]", "string"),
        new("paths.normalize", "path: string", "string"),
        new("paths.dirname", "path: string", "string | null"),
        new("paths.extname", "path: string", "string | null"),
        new("paths.basename", "path: string, suffix?: string", "string | null"),
        new("paths.isAbsolute", "path: string", "boolean"),
        new("paths.separator", Result: "string"),
        new("paths.delimiter", Result: "string"),
        new("screen.getDisplays", Result: "DisplayInfo[]"),
        new("screen.getDisplayAt", "x: number, y: number", "DisplayInfo | null"),
        new("window.getState", Result: "WindowState"),
        new("window.setTitle", "title: string"),
        new("window.setSize", "width: number, height: number"),
        new("window.setMinSize", "width: number, height: number"),
        new("window.setMaxSize", "width: number, height: number"),
        new("window.setSizeConstraints", "constraints?: WindowSizeConstraints | null"),
        new("window.setPosition", "x: number, y: number"),
        new("window.center"), new("window.focus"), new("window.show"), new("window.hide"),
        new("window.place", "anchor: 'topLeft' | 'topCenter' | 'topRight' | 'leftCenter' | 'center' | 'rightCenter' | " +
            "'bottomLeft' | 'bottomCenter' | 'bottomRight' | 'trayLeft' | 'trayRight' | 'trayCenter' | " +
            "'trayBottomLeft' | 'trayBottomRight' | 'trayBottomCenter' | 'tray', constrain?: boolean", "boolean"),
        new("window.minimize"), new("window.maximize"), new("window.restore"),
        new("window.toggleMaximize"), new("window.close"),
        new("window.setAlwaysOnTop", "enabled: boolean"),
        new("window.getAlwaysOnBottom", Result: "boolean | null"),
        new("window.setAlwaysOnBottom", "enabled: boolean", "boolean"),
        new("window.setResizable", "enabled: boolean"),
        new("window.startResizeDragging", "edge: 'left' | 'right' | 'top' | 'bottom' | 'topLeft' | 'topRight' | 'bottomLeft' | 'bottomRight'", "boolean"),
        new("window.getShadow", Result: "boolean | null"),
        new("window.setShadow", "enabled: boolean", "boolean"),
        new("window.setFullscreen", "enabled: boolean"),
        new("window.setSimpleFullscreen", "enabled: boolean", "boolean"),
        new("window.setFullscreenOnMonitor", "x: number, y: number", "boolean"),
        new("window.setDecorations", "enabled: boolean"),
        new("window.setIgnoreCursorEvents", "ignore: boolean"),
        new("window.setFocusable", "focusable: boolean"),
        new("window.setVisibleOnAllWorkspaces", "visible: boolean", "boolean"),
        new("window.setTaskbarVisible", "visible: boolean", "boolean"),
        new("window.getInputEnabled", Result: "boolean | null"),
        new("window.setInputEnabled", "enabled: boolean", "boolean"),
        new("window.getCursorPosition", Result: "{ readonly x: number; readonly y: number } | null"),
        new("window.setCursorPosition", "x: number, y: number", "boolean"),
        new("window.setCursorGrab", "enabled: boolean", "boolean"),
        new("window.setCursorIcon", "icon: WindowCursorIcon | null", "boolean"),
        new("window.setCursorVisible", "visible: boolean", "boolean"),
        new("window.getContentProtected", Result: "boolean | null"),
        new("window.setContentProtected", "enabled: boolean", "boolean"),
        new("window.getMinimizable", Result: "boolean | null"),
        new("window.setMinimizable", "enabled: boolean", "boolean"),
        new("window.getMaximizable", Result: "boolean | null"),
        new("window.setMaximizable", "enabled: boolean", "boolean"),
        new("window.getClosable", Result: "boolean | null"),
        new("window.setClosable", "enabled: boolean", "boolean"),
        new("window.toggleFullscreen"),
        new("webView.setZoom", "percent: number"),
        new("webView.zoomIn"), new("webView.zoomOut"), new("webView.resetZoom"),
        new("webView.goBack"), new("webView.goForward"), new("webView.reload"), new("webView.print"),
        new("dialogs.alert", "title: string, message: string, severity?: DialogMessageKind"),
        new("dialogs.confirm", "title: string, message: string, severity?: DialogMessageKind", "boolean"),
        new("dialogs.pickFile", "options?: FileDialogOptions", "string | null"),
        new("dialogs.pickFiles", "options?: FileDialogOptions", "string[]"),
        new("dialogs.pickFolder", "options?: FolderDialogOptions", "string | null"),
        new("dialogs.pickFolders", "options?: FolderDialogOptions", "string[]"),
        new("dialogs.saveFile", "suggestedName: string, options?: FileDialogOptions", "string | null"),
        new(PickFileWithAccess, "options?: FileDialogOptions", "PickedFile | null"),
        new(PickFilesWithAccess, "options?: FileDialogOptions", "PickedFile[]"),
        new(PickFolderWithAccess, "options?: ScopedFolderDialogOptions", "PickedFile | null"),
        new(PickFoldersWithAccess, "options?: ScopedFolderDialogOptions", "PickedFile[]"),
        new(SaveFileWithAccess, "suggestedName: string, options?: FileDialogOptions", "PickedFile | null"),
        new("clipboard.readText", Result: "string | null"),
        new(ClipboardImageRead, Result: "{ readonly width: number; readonly height: number; readonly rgba: ArrayBuffer } | null", Stream: true),
        new(ClipboardImageWrite, "width: number, height: number, rgba: ArrayBuffer | ArrayBufferView", ClientOnly: true),
        new(ClipboardImageBegin, WireArity: 2, ClientVisible: false),
        new(ClipboardImageChunk, WireArity: 3, ClientVisible: false, BinaryIndex: 2),
        new(ClipboardImageAbort, WireArity: 1, ClientVisible: false),
        new(ImageFromBytes, "data: ArrayBuffer | ArrayBufferView", "DesktopImage", BinaryIndex: 0, Stream: true),
        new(ImageFromFile, "root: string, path: string", "DesktopImage", Stream: true),
        new(ImageFromRgba, "width: number, height: number, rgba: ArrayBuffer | ArrayBufferView", "DesktopImage", ClientOnly: true),
        new("clipboard.writeText", "text: string"),
        new("clipboard.writeHtml", "html: string, plainText?: string | null"),
        new("clipboard.writeSensitiveText", "text: string"),
        new("clipboard.clear"),
        new("browser.openUrl", "url: string"),
        new("log.trace", "message: string, options?: FrontendLogOptions"),
        new("log.debug", "message: string, options?: FrontendLogOptions"),
        new("log.info", "message: string, options?: FrontendLogOptions"),
        new("log.warn", "message: string, options?: FrontendLogOptions"),
        new("log.error", "message: string, options?: FrontendLogOptions"),
        new("log.critical", "message: string, options?: FrontendLogOptions"),
        new("opener.openPath", "path: string", "boolean"),
        new("opener.openUrl", "url: string", "boolean"),
        new("opener.openPathWith", "path: string, handler: string", "boolean"),
        new("opener.openUrlWith", "url: string, handler: string", "boolean"),
        new("opener.reveal", "path: string | readonly string[]", "boolean"),
        new("fs.roots", Result: "string[]"),
        new("fs.stat", "root: string, path: string", "FileRootEntry | null"),
        new("fs.readDir", "root: string, path: string", "FileRootEntry[]"),
        new("fs.readFile", "root: string, path: string", "ArrayBuffer"),
        new("fs.readTextFile", "root: string, path: string", "string"),
        new("fs.readChunks", "root: string, path: string", "ArrayBuffer", Stream: true),
        new("fs.assetUrl", "root: string, path: string", "string"),
        new("fs.revokeAssetUrl", "url: string", "boolean"),
        new(FileOpen, "root: string, path: string, options?: FileOpenOptions", "HostFileHandle", WireArity: 3),
        new("fs.handleRead", WireArity: 2, ClientVisible: false),
        new("fs.handleWrite", WireArity: 2, ClientVisible: false, BinaryIndex: 1),
        new("fs.handleSeek", WireArity: 3, ClientVisible: false),
        new("fs.handleStat", WireArity: 1, ClientVisible: false),
        new("fs.handleTruncate", WireArity: 2, ClientVisible: false),
        new("fs.writeFile", "root: string, path: string, data: ArrayBuffer | ArrayBufferView, mode?: FileWriteMode", BinaryIndex: 2),
        new("fs.writeTextFile", "root: string, path: string, text: string, mode?: FileWriteMode"),
        new("fs.mkdir", "root: string, path: string, recursive?: boolean"),
        new("fs.truncate", "root: string, path: string, length?: number"),
        new("fs.copyFile", "root: string, source: string, destination: string, replace?: boolean"),
        new("fs.rename", "root: string, source: string, destination: string"),
        new("fs.remove", "root: string, path: string, recursive?: boolean", "boolean"),
        new(FileWatch, "root: string, path: string | readonly string[], options?: boolean | FileWatchOptions", "FileRootChange", Stream: true),
        new(RestoreSelections, Result: "RememberedSelection[]"),
        new(ForgetSelection, "id: string", Result: "boolean"),
        new(HttpFetch, "input: string | URL | Request, init?: HttpRequestOptions", "Response", WireArity: 2),
        new(FileUpload, "root: string, path: string, url: string | URL, options?: FileUploadOptions", "FileUploadResult", WireArity: 3),
        new(FileDownload, "root: string, path: string, url: string | URL, options?: FileDownloadOptions", "FileTransferResult", WireArity: 3),
        new(WebSocketConnect, "url: string | URL, options?: WebSocketOptions", "HostWebSocket", WireArity: 1),
        new("webSocket.sendText", WireArity: 2, ClientVisible: false),
        new("webSocket.sendBinary", WireArity: 2, ClientVisible: false),
        new("webSocket.close", WireArity: 3, ClientVisible: false),
        new("notifications.show", "title: string, message: string"),
        new("notifications.send", "title: string, message: string", "NotificationResult"),
        new("notifications.getPermission", Result: "'allowed' | 'denied' | 'undetermined' | 'unavailable' | 'unsupported' | 'failed'"),
        new("notifications.requestPermission", Result: "'allowed' | 'denied' | 'undetermined' | 'unavailable' | 'unsupported' | 'failed'"),
        new("theme.get", Result: "SystemTheme"),
        new("files.acceptsDrops", Result: "boolean"),
        new("activation.getInitialArguments", Result: "string[]"),
        new("activation.getInitialDeepLinks", Result: "string[]"),
        new("activation.getInitialFiles", Result: "string[]"),
        new(ShortcutRegister, "accelerator: string, signal?: globalThis.AbortSignal", WireArity: 1),
        new("shortcuts.unregister", "accelerator: string", "boolean"),
        new("shortcuts.isRegistered", "accelerator: string", "boolean"),
        new(ShortcutRegisterMany, "accelerators: readonly string[], signal?: globalThis.AbortSignal", WireArity: 1),
        new("shortcuts.unregisterMany", "accelerators: readonly string[]", "number"),
        new("shortcuts.unregisterAll", Result: "number"),
        new("shortcuts.list", Result: "string[]"),
        new("menus.popup", "items: readonly MenuItem[]"),
        new("taskbar.setProgress", "percent: number, state?: TaskbarProgressState"),
        new("taskbar.setIndeterminateProgress"), new("taskbar.clearProgress"),
        new("taskbar.setBadge", "text: string"),
        new("taskbar.setOverlayIcon", "name: string | null", "boolean"),
        new("taskbar.flash", "enabled: boolean"),
        new("taskbar.requestUserAttention", "attention: 'critical' | 'informational' | null", "boolean"),
        new("appActions.list", Result: "string[]"),
        new("appActions.getInitial", Result: "string | null"),
        new("appActions.setVisible", "ids: readonly string[]"),
        new("settings.read", "key: string", "SettingValue"),
        new("settings.write", "key: string, value: SettingValue"),
        new("settings.remove", "key: string", "boolean"),
        new("settings.clear"),
        new("stores.list", Result: "string[]"),
        new("stores.read", "store: string, key: string", "SettingValue"),
        new("stores.has", "store: string, key: string", "boolean"),
        new("stores.entries", "store: string", "Readonly<Record<string, SettingValue>>"),
        new("stores.write", "store: string, key: string, value: SettingValue"),
        new("stores.remove", "store: string, key: string", "boolean"),
        new("stores.clear", "store: string"), new("stores.reset", "store: string"),
        new("stores.save", "store: string"), new("stores.reload", "store: string, replace?: boolean"),
        new("window.setBackdrop", "backdrop: WindowBackdrop"),
        new("window.setTitleBarTheme", "theme: TitleBarTheme"),
        new("window.getMacEffectiveTheme", Result: "SystemTheme | null"),
        new("window.setMacTitleBarStyle", "style: 'visible' | 'transparent' | 'overlay' | 'hidden' | 'hiddenInset' | 'hiddenInsetUnified', " +
            "options?: boolean | { readonly hideTitle?: boolean; readonly extendContent?: boolean }", "boolean"),
        new("storage.getProfile", Result: "string | null"),
        new("storage.clear", "data: 'cache' | 'cookies' | 'both'"),
        new("storage.clearAll"),
        new("devTools.open"),
        new("startup.isEnabled", Result: "boolean"),
        new("startup.setEnabled", "enabled: boolean", "boolean"),
        new("windowState.save"), new("windowState.restore", Result: "boolean"), new("windowState.reset"),
        new("updater.isAvailable", Result: "boolean"),
        new("updater.check", Result: "DesktopUpdateRelease | null"),
        new(UpdateDownload, "id: string, signal?: globalThis.AbortSignal", WireArity: 1),
        new("updater.discard", "id: string"),
        new("updater.install", "id: string")
    ];
}
