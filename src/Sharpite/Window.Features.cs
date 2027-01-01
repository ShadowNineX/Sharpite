namespace Sharpite;

/// <summary>Appearance of the native title bar on a framed window.</summary>
public enum TitleBarTheme
{
    /// <summary>Follow the desktop's app appearance, including changes while running.</summary>
    System,
    /// <summary>Request a light title bar.</summary>
    Light,
    /// <summary>Request a dark title bar.</summary>
    Dark
}

/// <summary>The level of attention to request from the desktop shell.</summary>
public enum WindowAttention
{
    /// <summary>Requests sustained attention where the shell distinguishes levels.</summary>
    Critical = 1,
    /// <summary>Requests a brief indication where the shell distinguishes levels.</summary>
    Informational = 2
}

/// <summary>Requested native surface behind a transparent page. Availability depends on the compositor.</summary>
public enum WindowBackdrop
{
    /// <summary>No special surface.</summary>
    None,
    /// <summary>System blur where supported.</summary>
    Blur,
    /// <summary>Windows Mica surface.</summary>
    Mica,
    /// <summary>Windows Acrylic surface.</summary>
    Acrylic
}

/// <summary>Data to remove from the calling webview's profile.</summary>
[Flags]
public enum WebViewData
{
    /// <summary>Cached responses on disk.</summary>
    Cache = 1,
    /// <summary>Cookies, including login sessions.</summary>
    Cookies = 2,
    /// <summary>Both cache and cookies.</summary>
    CacheAndCookies = Cache | Cookies
}

/// <summary>Parts of a window's state that can be saved and restored independently.</summary>
[Flags]
public enum WindowStateParts
{
    /// <summary>No automatic persistence.</summary>
    None = 0,
    /// <summary>The normal window size.</summary>
    Size = 1,
    /// <summary>The normal desktop position.</summary>
    Position = 2,
    /// <summary>Whether the normal window is maximized.</summary>
    Maximized = 4,
    /// <summary>Whether the window is shown. Hiding the main window on restore requires an active tray.</summary>
    Visible = 8,
    /// <summary>Whether the window is fullscreen.</summary>
    Fullscreen = 16,
    /// <summary>Whether the window uses the system's native frame.</summary>
    Decorations = 32,
    /// <summary>All supported state.</summary>
    All = Size | Position | Maximized | Visible | Fullscreen | Decorations
}

public sealed partial class WindowOptions
{
    internal const WindowStateParts LegacyPlacementParts = WindowStateParts.Size | WindowStateParts.Position | WindowStateParts.Maximized;
    internal string? ProfileName;
    internal bool Drops, InspectOnLoad;
    internal WindowStateParts RememberedParts;
    internal WindowBackdrop Surface;
    internal TitleBarTheme FrameTheme;

    /// <summary>Chooses the native title bar appearance before the window is shown. Defaults to the system theme.</summary>
    /// <param name="theme">The requested appearance. Borderless windows have no native title bar.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Desktops without per-window theming keep their standard decorations.</remarks>
    public WindowOptions TitleBarTheme(TitleBarTheme theme)
    {
        if (!Enum.IsDefined(theme)) throw new ArgumentOutOfRangeException(nameof(theme));
        FrameTheme = theme;
        return this;
    }

    /// <summary>Shares a persistent profile only with windows using this app ID and profile name.</summary>
    /// <remarks>Windows and Linux isolate configured browser permissions by policy and origin.
    /// WebView2 also isolates windows by their autofill and scrollbar choices.</remarks>
    public WindowOptions Profile(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ProfileName = DesktopInput.Text(name);
        return this;
    }

    internal WebView2StartOptions WebView2Options { get; private set; }
    internal bool PageJavaScriptDisabled { get; private set; }
    internal string? WebViewUserAgent { get; private set; }

    /// <summary>Overrides the user agent for this system webview.</summary>
    /// <param name="userAgent">From 1 to 1024 printable ASCII characters without outer spaces, or null for the engine default.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions UseWebViewUserAgent(string? userAgent)
    {
        if (userAgent is not null && (userAgent.Length is < 1 or > 1024 ||
            userAgent[0] == ' ' || userAgent[^1] == ' ' || userAgent.AsSpan().ContainsAnyExceptInRange(' ', '~')))
            throw new ArgumentException("Supply a printable ASCII user agent of 1 to 1024 characters without outer spaces.", nameof(userAgent));
        WebViewUserAgent = userAgent;
        return this;
    }

    /// <summary>Disables page JavaScript and the Sharpite bridge in this window.</summary>
    /// <param name="disabled">Whether this window displays content without page scripts.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Static content and host-directed navigation remain available. Interactive Razor and frontend bindings require JavaScript.</remarks>
    public WindowOptions DisablePageJavaScript(bool disabled = true)
    {
        PageJavaScriptDisabled = disabled;
        return this;
    }

    /// <summary>Disables WebView2 general autofill for this window's browsing profile.</summary>
    /// <param name="disabled">Whether to use a profile with general autofill disabled.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>This requires the Windows system webview and uses a separate profile.
    /// Password saving is controlled by a separate WebView2 setting.</remarks>
    public WindowOptions DisableWebView2GeneralAutofill(bool disabled = true)
    {
        if (disabled) WebView2Options |= WebView2StartOptions.DisableGeneralAutofill;
        else WebView2Options &= ~WebView2StartOptions.DisableGeneralAutofill;
        return this;
    }

    /// <summary>Requests Fluent overlay scrollbars for the Windows system webview.</summary>
    /// <param name="enabled">Whether to request overlay scrollbars.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>The option uses a separate browsing profile. Older WebView2 runtimes can retain their default scrollbars.</remarks>
    public WindowOptions UseWebView2OverlayScrollbars(bool enabled = true)
    {
        if (enabled) WebView2Options |= WebView2StartOptions.FluentOverlayScrollbars;
        else WebView2Options &= ~WebView2StartOptions.FluentOverlayScrollbars;
        return this;
    }

    /// <summary>Starts this window in a Windows WebView2 InPrivate session.</summary>
    /// <param name="enabled">Whether to use InPrivate browsing.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>InPrivate windows use a separate WebView2 user data folder and do not request Windows account sign-in.</remarks>
    public WindowOptions UseWebView2InPrivateMode(bool enabled = true)
    {
        if (enabled) WebView2Options |= WebView2StartOptions.InPrivate;
        else WebView2Options &= ~WebView2StartOptions.InPrivate;
        return this;
    }

    /// <summary>Blocks browser-initiated downloads in the Windows system webview.</summary>
    /// <param name="disabled">Whether to cancel browser downloads in this window.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Requires a WebView2 runtime that supports the download-starting event.</remarks>
    public WindowOptions DisableWebView2Downloads(bool disabled = true)
    {
        if (disabled) WebView2Options |= WebView2StartOptions.DisableDownloads;
        else WebView2Options &= ~WebView2StartOptions.DisableDownloads;
        return this;
    }

    /// <summary>Disables browser zoom shortcuts in the Windows system webview.</summary>
    /// <param name="disabled">Whether to block zoom hotkeys and Ctrl+mouse wheel.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Programmatic page zoom remains available. The setting is specific to this window.</remarks>
    public WindowOptions DisableWebView2ZoomControls(bool disabled = true)
    {
        if (disabled) WebView2Options |= WebView2StartOptions.DisableZoomControls;
        else WebView2Options &= ~WebView2StartOptions.DisableZoomControls;
        return this;
    }

    /// <summary>Disables browser-specific accelerator keys in the Windows system webview.</summary>
    /// <param name="disabled">Whether to disable browser-specific keyboard shortcuts.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Movement and text editing shortcuts remain enabled. This setting is specific to this window.</remarks>
    public WindowOptions DisableWebView2BrowserAcceleratorKeys(bool disabled = true)
    {
        if (disabled) WebView2Options |= WebView2StartOptions.DisableBrowserAcceleratorKeys;
        else WebView2Options &= ~WebView2StartOptions.DisableBrowserAcceleratorKeys;
        return this;
    }

    /// <summary>Sets touch-based history navigation in the Windows system webview.</summary>
    /// <param name="enabled">Whether to allow navigation gestures. Null keeps the WebView2 default.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWebView2SwipeNavigation(bool? enabled = true)
    {
        WebView2Options &= ~(WebView2StartOptions.DisableSwipeNavigation | WebView2StartOptions.EnableSwipeNavigation);
        WebView2Options |= enabled switch
        {
            true => WebView2StartOptions.EnableSwipeNavigation,
            false => WebView2StartOptions.DisableSwipeNavigation,
            null => WebView2StartOptions.None,
        };
        return this;
    }

    /// <summary>Sets whether the Windows system webview prompts to save new passwords.</summary>
    /// <param name="enabled">Whether to enable password saving. Null keeps the WebView2 profile default.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>An explicit setting uses its own browsing profile. Existing saved passwords are unaffected.</remarks>
    public WindowOptions EnableWebView2PasswordAutosave(bool? enabled = true)
    {
        WebView2Options &= ~(WebView2StartOptions.DisablePasswordAutosave | WebView2StartOptions.EnablePasswordAutosave);
        WebView2Options |= enabled switch
        {
            true => WebView2StartOptions.EnablePasswordAutosave,
            false => WebView2StartOptions.DisablePasswordAutosave,
            null => WebView2StartOptions.None,
        };
        return this;
    }

    /// <summary>Sets native CSS drag-region support in the Windows system webview.</summary>
    /// <param name="enabled">Enable <c>app-region</c> CSS, disable it, or use null for Sharpite's automatic behavior.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>An explicit choice requires a compatible WebView2 runtime. Enabling this setting requires a trusted local top-level window.
    /// Sharpite's own caption controls and Snap Layout integration continue to work independently.</remarks>
    public WindowOptions UseWebView2NonClientRegions(bool? enabled = true)
    {
        WebView2Options &= ~WebView2StartOptions.NonClientRegions;
        WebView2Options |= enabled switch
        {
            true => WebView2StartOptions.EnableNonClientRegions,
            false => WebView2StartOptions.DisableNonClientRegions,
            null => WebView2StartOptions.None,
        };
        return this;
    }

    /// <summary>Opt in to native file drop handling. Grant FileDrops separately to expose paths to a local page.</summary>
    public WindowOptions AcceptFileDrops(bool enabled = true) { Drops = enabled; return this; }

    /// <summary>Restores normal size, desktop position and maximized state across runs.</summary>
    public WindowOptions PersistState(bool enabled = true) => PersistState(enabled ? LegacyPlacementParts : WindowStateParts.None);

    /// <summary>Saves and restores the selected window state across runs.</summary>
    /// <param name="parts">State to persist. Use <see cref="WindowStateParts.None"/> to disable automatic persistence.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions PersistState(WindowStateParts parts)
    {
        ValidateStateParts(parts);
        RememberedParts = parts;
        return this;
    }

    internal static void ValidateStateParts(WindowStateParts parts)
    {
        if ((parts & ~WindowStateParts.All) != 0) throw new ArgumentOutOfRangeException(nameof(parts));
    }

    /// <summary>Requests a native backdrop with transparent web content. Unsupported desktops keep the default surface.</summary>
    public WindowOptions Backdrop(WindowBackdrop backdrop)
    {
        if (!Enum.IsDefined(backdrop)) throw new ArgumentOutOfRangeException(nameof(backdrop));
        Surface = backdrop;
        if (backdrop != WindowBackdrop.None) Transparent = true;
        return this;
    }

    /// <summary>Open the inspector on the first successful load of this window.</summary>
    public WindowOptions OpenDevTools(bool enabled = true) { InspectOnLoad = enabled; return this; }
}

public sealed partial class Window
{
    private bool inspectorRequested;
    private Feature taskbarProgress = Feature.Progress;
    private int taskbarProgressValue = -1;
    private string taskbarBadge = "";
    private string? taskbarOverlayIcon;

    /// <summary>Gets the configured browsing profile name or null for the backend default.</summary>
    public string? Profile => Options.ProfileName;

    internal string ProfileKey => Native.Windows && webViewUserAgent is { } userAgent
        ? SharpiteApp.StorageKey(app.Info.Id + "\0webview2-user-agent\0" + userAgent + "\0" + WebView2ProfileKey)
        : WebView2ProfileKey;

    private string WebView2ProfileKey => (webView2Options & WebView2StartOptions.InPrivate) != 0
        ? SharpiteApp.StorageKey(app.Info.Id + "\0webview2-in-private\0" + ScrollbarProfileKey)
        : ScrollbarProfileKey;

    private string ScrollbarProfileKey => (webView2Options & WebView2StartOptions.FluentOverlayScrollbars) != 0
        ? SharpiteApp.StorageKey(app.Info.Id + "\0webview2-overlay-scrollbars\0" + AutofillProfileKey)
        : AutofillProfileKey;

    private string AutofillProfileKey => (webView2Options & WebView2StartOptions.DisableGeneralAutofill) != 0
        ? SharpiteApp.StorageKey(app.Info.Id + "\0webview2-no-autofill\0" + PasswordAutosaveProfileKey)
        : PasswordAutosaveProfileKey;

    private string PasswordAutosaveProfileKey => webView2Options switch
    {
        var options when (options & WebView2StartOptions.EnablePasswordAutosave) != 0 =>
            SharpiteApp.StorageKey(app.Info.Id + "\0webview2-save-passwords\0" + BaseProfileKey),
        var options when (options & WebView2StartOptions.DisablePasswordAutosave) != 0 =>
            SharpiteApp.StorageKey(app.Info.Id + "\0webview2-no-passwords\0" + BaseProfileKey),
        _ => BaseProfileKey,
    };

    private string BaseProfileKey => webPermissions != default && !OperatingSystem.IsMacOS()
        ? SharpiteApp.StorageKey(app.Info.Id + "\0web-permissions\0" + webPermissions.Fingerprint +
            "\0" + WebOrigin.Key(permissionOrigin) + "\0" + Profile)
        : app.LocalhostOrigin is not null
        ? SharpiteApp.StorageKey(app.Info.Id + "\0localhost\0" + Profile)
        : Profile is null ? "" : SharpiteApp.StorageKey(app.Info.Id + "\0" + Profile);

    /// <summary>Occurs once per absolute path dropped on a window configured with AcceptFileDrops.</summary>
    public event Action<string>? FileDropped;

    internal void FileDrop(string path)
    {
        if (!Options.Drops || !Path.IsPathFullyQualified(path)) return;
        DesktopEvent("files.dropped", path);
        FileDropped?.Invoke(path);
    }

    // A later launch can recreate a destroyed window before its page has registered handlers.
    private readonly Dictionary<string, Queue<object>> pendingLaunches = [];

    internal void DesktopEvent(string name, object value)
    {
        var wireName = DesktopMethod.Prefix + name;
        if (!PermitsEvent(wireName)) return;
        if ((name.StartsWith("activation.", StringComparison.Ordinal) || name == "appActions.invoked") &&
            document?.Observes(wireName) != true)
        {
            if (!pendingLaunches.TryGetValue(wireName, out var queue)) pendingLaunches.Add(wireName, queue = new());
            if (queue.Count == 128) queue.Dequeue();
            queue.Enqueue(value);
            return;
        }
        document?.DesktopEvent(wireName, value);
    }

    internal void Subscribed(Document sender, string name)
    {
        if (sender != document || !pendingLaunches.Remove(name, out var queue)) return;
        foreach (var value in queue) sender.DesktopEvent(name, value);
    }

    private void Extra(Feature kind, int value = 0, string text = "")
    {
        if ((kind == Feature.Progress && value is < -2 or > 100) ||
            (kind is Feature.ProgressPaused or Feature.ProgressError && value is < 0 or > 100))
            throw new ArgumentOutOfRangeException(nameof(value));
        if (kind == Feature.Backdrop && !Enum.IsDefined((WindowBackdrop)value))
            throw new ArgumentOutOfRangeException(nameof(value));
        if (kind == Feature.TitleBarTheme && !Enum.IsDefined((TitleBarTheme)value))
            throw new ArgumentOutOfRangeException(nameof(value));
        if (kind == Feature.ClearData && value is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(value));
        if (app.Chromium is { } browser && kind is Feature.DevTools or Feature.ClearData)
        {
            browser.Send(kind == Feature.DevTools ? BrowserCommand.Inspect : BrowserCommand.Clear, Id, value);
            return;
        }
        if (!ApplyFeature(kind, value, DesktopInput.Text(text)))
            throw new PlatformNotSupportedException($"The desktop could not perform {kind}.");
    }

    private bool ApplyFeature(Feature kind, int value, string text)
    {
        if (kind == Feature.Backdrop && Options.WindowsMaskEnabled)
            return value == (int)WindowBackdrop.None;
        if (OperatingSystem.IsMacOS() && kind == Feature.Backdrop)
            text = ((int)Options.MacMaterial).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (OperatingSystem.IsLinux() && kind is Feature.Progress or Feature.ProgressPaused or Feature.ProgressError or Feature.Badge)
            return ApplyLinuxLauncherFeature(kind, value, text);
        if (OperatingSystem.IsWindows() && kind is Feature.Progress or Feature.ProgressPaused or Feature.ProgressError or Feature.Badge or Feature.Flash or Feature.Backdrop)
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return false;
            if (!WindowsTaskbar.Apply(Native.sp_win32_window(Id), kind, value, text)) return false;
            if (kind is Feature.Progress or Feature.ProgressPaused or Feature.ProgressError)
            {
                taskbarProgress = kind;
                taskbarProgressValue = value;
            }
            else if (kind == Feature.Badge)
            {
                taskbarBadge = text;
                taskbarOverlayIcon = null;
            }
            return true;
        }
        return Native.sp_extra(Id, kind, value, text) != 0;
    }

    internal void RestoreTaskbar()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return;
        nint handle = Native.sp_win32_window(Id);
        if (taskbarProgressValue != -1) WindowsTaskbar.Apply(handle, taskbarProgress, taskbarProgressValue, "");
        if (Native.Windows && taskbarOverlayIcon is { } icon) WindowsTaskbar.SetOverlayIcon(handle, icon);
        else if (taskbarBadge.Length != 0) WindowsTaskbar.Apply(handle, Feature.Badge, 0, taskbarBadge);
    }

    /// <summary>Sets a Windows taskbar overlay icon, or clears the overlay.</summary>
    /// <param name="path">An ICO file path relative to the application base directory, or null to clear.</param>
    /// <returns>Whether the Windows shell accepted the request.</returns>
    /// <remarks>The text badge and the icon share one overlay. Keep the ICO available so it can be reapplied if Explorer rebuilds the taskbar.</remarks>
    public Task<bool> SetTaskbarOverlayIconAsync(string? path)
    {
        if (path is not null) path = Path.GetFullPath(path, AppContext.BaseDirectory);
        return app.OnUiAsync(() => ApplyTaskbarOverlayIcon(path));
    }

    private bool ApplyTaskbarOverlayIcon(string? path)
    {
        if (!Native.Windows || !WindowsTaskbar.SetOverlayIcon(Native.sp_win32_window(Id), path)) return false;
        taskbarOverlayIcon = path;
        taskbarBadge = "";
        return true;
    }

    private bool ApplyNamedTaskbarOverlayIcon(string? name)
    {
        if (name is null) return ApplyTaskbarOverlayIcon(null);
        return Options.TaskbarOverlayIcons.TryGetValue(name, out var path) && ApplyTaskbarOverlayIcon(path);
    }

    private void ConfigureFeatures()
    {
        ConfigureFileDrops();
        if (Options.Surface != WindowBackdrop.None && !ApplyFeature(Feature.Backdrop, (int)Options.Surface, ""))
            app.Report(new("backdrop", $"{Options.Surface} is unavailable.", Name));
    }

    /// <summary>Sets taskbar progress from 0 to 100. Use -1 to clear or -2 for indeterminate progress.</summary>
    public Task SetProgressAsync(int percent) => app.DispatchAsync(() => Extra(Feature.Progress, percent));

    /// <summary>Sets a short taskbar or dock badge. Empty text clears it.</summary>
    public Task SetBadgeAsync(string text) => app.DispatchAsync(() => Extra(Feature.Badge, text: text));

    /// <summary>Requests or cancels desktop attention.</summary>
    public Task FlashAsync(bool enabled = true) => app.DispatchAsync(() => Extra(Feature.Flash, enabled ? 1 : 0));

    /// <summary>Requests desktop attention for this window without bringing it to the foreground.</summary>
    /// <param name="attention">The requested attention level, or null to withdraw a request.</param>
    /// <returns>Whether the native window handled the request. A focused window needs no new indication.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The attention level is undefined.</exception>
    /// <exception cref="InvalidOperationException">The app is not running.</exception>
    public Task<bool> RequestUserAttentionAsync(WindowAttention? attention)
    {
        if (attention is { } level && !Enum.IsDefined(level)) throw new ArgumentOutOfRangeException(nameof(attention));
        return app.OnUiAsync(() => ApplyUserAttention(attention));
    }

    private bool ApplyUserAttention(WindowAttention? attention)
    {
        if (Native.Windows)
            return WindowsTaskbar.RequestUserAttention(Native.sp_win32_window(Id), attention);
        if (!TryInspect(out var info)) return false;
        if (attention is not null && info.Focused != 0) return true;
        int mode = attention switch
        {
            null => 0,
            WindowAttention.Critical => 2,
            _ => 1,
        };
        return Native.sp_extra(Id, Feature.Flash, mode, "") != 0;
    }

    /// <summary>Changes the native backdrop. Use a transparent window to see through the web content.</summary>
    public Task SetBackdropAsync(WindowBackdrop backdrop) => app.DispatchAsync(() => Extra(Feature.Backdrop, (int)backdrop));

    /// <summary>Changes this window's native title bar appearance without changing the desktop theme.</summary>
    /// <param name="theme">Use <see cref="TitleBarTheme.System"/> to resume following the system.</param>
    /// <returns>A task that completes after applying the request on the UI thread.</returns>
    /// <exception cref="PlatformNotSupportedException">The desktop cannot apply the request.</exception>
    public Task SetTitleBarThemeAsync(TitleBarTheme theme) => app.DispatchAsync(() => Extra(Feature.TitleBarTheme, (int)theme));

    /// <summary>Opens the system webview inspector.</summary>
    public Task OpenDevToolsAsync() => app.DispatchAsync(() => Extra(Feature.DevTools, 1));

    /// <summary>Requests profile-wide removal of cache, cookies, or both. Completion means the request was accepted.</summary>
    public Task ClearWebViewDataAsync(WebViewData data) => app.DispatchAsync(() => Extra(Feature.ClearData, (int)data));
}
