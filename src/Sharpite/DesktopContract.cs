namespace Sharpite;

// Compiled into both the host and the binding generator. A colon separates
// this private namespace from valid application method and event names.
internal sealed record DesktopMethod(string Name, string Parameters = "", string Result = "void")
{
    internal const string Prefix = "desktop:";
    internal const string Changed = Prefix + "window.changed";
    internal string Group { get; } = Name[..Name.IndexOf('.')];
    internal string WireName { get; } = Prefix + Name;
    internal int Arity { get; } = Parameters.Length == 0 ? 0 : Parameters.Count(c => c == ',') + 1;
    internal int RequiredArity => Parameters.Contains("?:", StringComparison.Ordinal) ? Arity - 1 : Arity;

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
        ("shortcuts.pressed", "onPressed", "string"),
        ("menus.selected", "onSelected", "string"),
        ("appActions.invoked", "onInvoked", "string"),
        ("activation.activated", "onActivated", "string[]"),
        ("activation.deepLink", "onDeepLink", "string")
    ];

    internal static readonly DesktopMethod[] All =
    [
        new("app.getInfo", Result: "AppInfo"),
        new("app.show"), new("app.hide"), new("app.quit"),
        new("windows.list", Result: "string[]"),
        new("windows.open", "name: string, page: string, title: string, width: number, height: number"),
        new("windows.focus", "name: string", "boolean"),
        new("windows.close", "name: string", "boolean"),
        new("paths.get", Result: "DesktopPaths"),
        new("screen.getDisplays", Result: "DisplayInfo[]"),
        new("window.getState", Result: "WindowState"),
        new("window.setTitle", "title: string"),
        new("window.setSize", "width: number, height: number"),
        new("window.setMinSize", "width: number, height: number"),
        new("window.setMaxSize", "width: number, height: number"),
        new("window.setPosition", "x: number, y: number"),
        new("window.center"), new("window.focus"), new("window.show"), new("window.hide"),
        new("window.minimize"), new("window.maximize"), new("window.restore"),
        new("window.toggleMaximize"), new("window.close"),
        new("window.setAlwaysOnTop", "enabled: boolean"),
        new("window.setResizable", "enabled: boolean"),
        new("window.setFullscreen", "enabled: boolean"),
        new("window.toggleFullscreen"),
        new("webView.setZoom", "percent: number"),
        new("webView.zoomIn"), new("webView.zoomOut"), new("webView.resetZoom"),
        new("webView.goBack"), new("webView.goForward"), new("webView.reload"), new("webView.print"),
        new("dialogs.alert", "title: string, message: string"),
        new("dialogs.confirm", "title: string, message: string", "boolean"),
        new("dialogs.pickFile", "options?: FileDialogOptions", "string | null"),
        new("dialogs.pickFiles", "options?: FileDialogOptions", "string[]"),
        new("dialogs.pickFolder", "options?: FolderDialogOptions", "string | null"),
        new("dialogs.saveFile", "suggestedName: string, options?: FileDialogOptions", "string | null"),
        new("clipboard.readText", Result: "string | null"),
        new("clipboard.writeText", "text: string"),
        new("clipboard.clear"),
        new("browser.openUrl", "url: string"),
        new("notifications.show", "title: string, message: string"),
        new("notifications.send", "title: string, message: string", "NotificationResult"),
        new("theme.get", Result: "SystemTheme"),
        new("files.acceptsDrops", Result: "boolean"),
        new("activation.getInitialArguments", Result: "string[]"),
        new("activation.getInitialDeepLinks", Result: "string[]"),
        new("shortcuts.register", "accelerator: string"),
        new("shortcuts.unregister", "accelerator: string", "boolean"),
        new("menus.popup", "items: readonly MenuItem[]"),
        new("taskbar.setProgress", "percent: number, state?: TaskbarProgressState"),
        new("taskbar.setIndeterminateProgress"), new("taskbar.clearProgress"),
        new("taskbar.setBadge", "text: string"),
        new("taskbar.flash", "enabled: boolean"),
        new("appActions.list", Result: "string[]"),
        new("appActions.getInitial", Result: "string | null"),
        new("appActions.setVisible", "ids: readonly string[]"),
        new("settings.read", "key: string", "SettingValue"),
        new("settings.write", "key: string, value: SettingValue"),
        new("settings.remove", "key: string", "boolean"),
        new("settings.clear"),
        new("window.setBackdrop", "backdrop: WindowBackdrop"),
        new("window.setTitleBarTheme", "theme: TitleBarTheme"),
        new("storage.getProfile", Result: "string | null"),
        new("storage.clear", "data: 'cache' | 'cookies' | 'both'"),
        new("devTools.open"),
        new("startup.isEnabled", Result: "boolean"),
        new("startup.setEnabled", "enabled: boolean", "boolean"),
        new("windowState.save"), new("windowState.reset")
    ];
}
