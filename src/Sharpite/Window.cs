using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Sharpite;

// Mirrors sp_window_command in rust/src/abi.rs.
internal enum WindowAction { Drag = 1, Minimize, Maximize, Restore, ToggleMaximize }

internal interface IComponentHost : IAsyncDisposable
{
    void Receive(Uri uri, string message);
}

internal sealed class ComponentChannel(Action<Action> dispatch, Action<Envelope> send)
{
    internal IComponentHost? Host { get; set; }

    internal void Send(IComponentHost sender, string kind, string value) => dispatch(() =>
    {
        // A retiring renderer may post during or after its asynchronous disposal.
        if (ReferenceEquals(Host, sender))
            send(new(kind, Data: JsonSerializer.SerializeToElement(value, BridgeJson.Default.String)));
    });
}

/// <summary>Represents an open native window and its current document.</summary>
public sealed partial class Window
{
    private readonly SharpiteApp app;
    private readonly Func<Window, IComponentHost>? components;
    private readonly IComponentAssets? componentAssets;
    private readonly string secret = BridgeScript.CreateSecret();
    private volatile Document? document;
    private IsolationSession? isolation;
    private Uri? location;
    private readonly ComponentChannel razor;
    private readonly bool hasBinaryAssetOrigin;
    private bool UseBinaryUploads => hasBinaryAssetOrigin && app.SupportsBinaryUploads;
    private bool hasMaximizeRegion;
    internal Uri BaseUri { get; }
    private string FileAssetOrigin => OperatingSystem.IsWindows() || app.Backend == WebViewBackend.Chromium
        ? FileAssets.HttpsOrigin : FileAssets.SchemeOrigin;
    internal int Id { get; }
    internal bool LoadFailed { get; private set; }
    internal WindowOptions Options { get; }
    internal bool PageJavaScriptDisabled { get; }
    private readonly WebView2StartOptions webView2Options;
    private readonly string? webViewUserAgent;
    internal string BindingOrigin => location is null ? "" : WebOrigin.Key(location);
    /// <summary>Gets the configured window name.</summary>
    public string Name => Options.Name;
    /// <summary>Gets the app root service provider. Scoped services should be resolved from an explicit scope.</summary>
    public IServiceProvider Services => app.Services;

    internal Window(SharpiteApp app, int id, WindowOptions options, Func<Window, IComponentHost>? components, Uri? developmentServer)
    {
        this.app = app;
        Id = id;
        Options = options;
        PageJavaScriptDisabled = options.PageJavaScriptDisabled;
        // Renderer continuations can switch between pool and UI threads. Post
        // both so a new interop call cannot overtake the queued render batch
        // that creates its target element.
        razor = new(app.Post, message => document?.Send(message));
        this.components = options.Remote is null && !options.DisplayOnly && !options.IsUpdateWindow &&
            !PageJavaScriptDisabled ? components : null;
        // A browser can preload framework scripts before Committed creates the document's renderer.
        if (this.components is not null) componentAssets = Services.GetService<IComponentAssets>();
        hasBinaryAssetOrigin = developmentServer is null && options.Remote is null &&
            options.ResourceSchemeName is null && (!OperatingSystem.IsMacOS() || options.MacBinaryAssets);
        Uri? directDevelopmentServer = app.InterceptAssets && AcceptsAssetMiddleware ? null : developmentServer;
        BaseUri = options.ResourceSchemeName is { } scheme ? app.GetResourceOrigin(scheme) :
            directDevelopmentServer ?? new Uri(OperatingSystem.IsWindows() || app.Backend == WebViewBackend.Chromium
                ? "https://sharpite.localhost/" : "sharpite://localhost/");
        webPermissions = options.WebPermissions;
        webView2Options = options.WebView2Options;
        if (options.WindowsMaskEnabled) webView2Options |= WebView2StartOptions.CompositionMask;
        if (options.PrivateBrowserSession && Native.Windows)
            webView2Options |= WebView2StartOptions.InPrivate | WebView2StartOptions.UniquePrivateProfile;
        browserDownloadsDisabled = options.BrowserDownloadsDisabled;
        browserDownloadDestination = options.BrowserDownloadDestination;
        browserDownloadCompleted = options.BrowserDownloadCompleted;
        if (browserDownloadsDisabled && Native.Windows)
            webView2Options |= WebView2StartOptions.DisableDownloads;
        macLinkPreviewsDisabled = options.MacLinkPreviewsDisabled;
        macAcceptFirstMouse = options.MacAcceptFirstMouse;
        macMagnification = options.MacMagnification;
        macSwipeNavigation = options.MacSwipeNavigation;
        macMinimumFontSize = options.MacMinimumFontSize;
        macWindowLevel = options.ConfiguredMacWindowLevel;
        MacFullscreenEscapeExitPrevented = options.MacFullscreenEscapeExitPrevented;
        dismissal = options.Dismissal;
        macInactiveSchedulingPolicy = options.MacInactiveScheduling;
        nativeOwnerHandle = options.NativeOwnerHandle;
        cooperativeOwnerProcessId = options.CooperativeOwnerProcessId;
        cooperativeOwnerLifetime = options.CooperativeOwnerLifetime;
        nativeChild = options.NativeChild;
        webViewUserAgent = options.WebViewUserAgent;
        permissionOrigin = options.Remote ?? BaseUri;
    }

    internal (string Script, string[] Origins) BuildBridge()
    {
        if (Options.DisplayOnly || PageJavaScriptDisabled) return ("", []);
        string[] origins = Options.Remote is null ? [BaseUri.GetLeftPart(UriPartial.Authority)] :
            Options.Grants.Keys.Where(_ => !OperatingSystem.IsLinux() || app.Chromium is not null)
                .Select(origin => new Uri(origin).GetLeftPart(UriPartial.Authority)).ToArray();
        var script = BridgeScript.Build(origins, secret, Options.Frameless && Options.Remote is null,
            app.FrontendDiagnostics && Options.Remote is null, UseBinaryUploads, components is not null,
            windowControls: Options.Remote is null, browserFileDrops: UsesWebView2FileDrops);
        return (script, origins);
    }

    internal Action? CreateShell()
    {
        CheckWebViewPermissions();
        CheckWebView2FileDrops();
        CheckWindowsMask();
        if (Options.PrivateBrowserSession && app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Private browser sessions require the desktop system webview.");
        if (webView2Options != WebView2StartOptions.None && (!Native.Windows || app.Backend != WebViewBackend.System))
            throw new PlatformNotSupportedException("WebView2 window options require the Windows system webview.");
        // Local window navigation stays within its app-owned origin, including after the webview is created.
        if ((webView2Options & WebView2StartOptions.EnableNonClientRegions) != 0 &&
            (Options.Remote is not null || Options.DisplayOnly || nativeChild is not null))
            throw new InvalidOperationException("WebView2 native CSS drag regions require a trusted local top-level window.");
        if (webViewUserAgent is not null && app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("A per-window user agent requires a system webview.");
        if (nativeOwnerHandle != 0 && (!Native.Windows || app.Backend != WebViewBackend.System))
            throw new PlatformNotSupportedException("A native window owner requires the Windows system webview.");
        if (nativeOwnerHandle != 0 && cooperativeOwnerProcessId == 0 && Native.Windows && !WindowsNativeOwner.IsValid(nativeOwnerHandle))
            throw new ArgumentException("The native owner must be a live, non-Sharpite top-level window on this process's UI thread.");
        cooperativeOwnerLifetime.ThrowIfCancellationRequested();
        if (Options.WindowsWindowShadow is not null && !Native.Windows)
            throw new PlatformNotSupportedException("The Win32 startup shadow setting requires Windows.");
        if (nativeChild is { } child)
        {
            if (!Native.Windows || app.Backend != WebViewBackend.System)
                throw new PlatformNotSupportedException("Native child embedding requires Windows WebView2.");
            if (!WindowsNativeChild.IsValid(child.Parent))
                throw new ArgumentException("The native parent must be a live, non-Sharpite window on this process's UI thread.");
            if (Owner is not null || Options.Transparent || Options.Items is not null || Options.Origin is not null ||
                Options.Centered || Options.Topmost || Options.FixedSize || Options.StartFullscreen ||
                Options.Minimum != default || Options.Maximum != default || Options.ContentSizeLimits is not null ||
                Options.RememberedParts != WindowStateParts.None || Options.Surface != WindowBackdrop.None || Options.WindowsWindowShadow is not null)
                throw new InvalidOperationException("Native child embedding cannot use top-level window options.");
        }
        if (Owner?.nativeChild is not null)
            throw new InvalidOperationException("An embedded child cannot own another window.");
        if (app.Chromium is not null && (Options.Transparent || IsMacNotch))
            throw new PlatformNotSupportedException("Transparent windows require the System backend.");
        PrepareMacNotch();
        bool browserDownloadPolicyPrepared = false;
        bool privateBrowserSessionPrepared = false;
        bool windowsMaskPrepared = false;
        bool hostDownloadsPrepared = false, shellCreated = false;
        bool macMagnificationPrepared = false, macSwipeNavigationPrepared = false;
        bool macMinimumFontSizePrepared = false;
        bool macWindowLevelPrepared = false;
        bool macFullscreenEscapePrepared = false;
        bool transientDismissalPrepared = false;
        bool macTabbingPrepared = false, macTitleBarPrepared = false, macShadowPrepared = false, macTrafficLightsPrepared = false;
        try
        {
            transientDismissalPrepared = PrepareTransientDismissal();
            PrepareMacLinkPreview();
            PrepareMacFirstMouse();
            macMagnificationPrepared = PrepareMacMagnification();
            macSwipeNavigationPrepared = PrepareMacSwipeNavigation();
            macMinimumFontSizePrepared = PrepareMacMinimumFontSize();
            macWindowLevelPrepared = PrepareMacWindowLevel();
            macFullscreenEscapePrepared = PrepareMacFullscreenEscape();
            PrepareMacInactiveScheduling();
            macTabbingPrepared = PrepareMacTabbing();
            macTitleBarPrepared = PrepareMacTitleBar();
            macTrafficLightsPrepared = PrepareMacTrafficLights();
            macShadowPrepared = PrepareMacWindowShadow();
            browserDownloadPolicyPrepared = PrepareBrowserDownloadPolicy();
            hostDownloadsPrepared = PrepareHostBrowserDownloads();
            var uri = Options.Remote ?? new Uri(BaseUri, Options.Page);
            var (script, origins) = BuildBridge();
            privateBrowserSessionPrepared = PreparePrivateBrowserSession();
            windowsMaskPrepared = PrepareWindowsMask();
            if (Native.sp_create_window(Id, Options.Caption, Options.Width, Options.Height, uri.AbsoluteUri, script,
                Options.Transparent ? 1 : 0, Options.Frameless ? 1 : 0, ProfileKey, Options.FrameTheme, Owner?.Id ?? 0,
                webView2Options, PageJavaScriptDisabled && app.Backend == WebViewBackend.System, webViewUserAgent, nativeOwnerHandle, nativeChild,
                Options.WindowsWindowShadow, cooperativeOwnerProcessId, Options.WindowsPalette, Options.WindowsCaptionIconVisible,
                Options.WindowsMaskDraggable) == 0)
                throw new InvalidOperationException($"Could not create window '{Name}'. Check your desktop runtime.");
            shellCreated = true;
            ObserveCooperativeNativeOwner();
            // Defer creating the cross-process child until shell setup has succeeded.
            return app.Chromium is { } browser ? () => browser.Open(this, uri, script, origins) : null;
        }
        finally
        {
            if (transientDismissalPrepared) CancelTransientDismissal();
            if (privateBrowserSessionPrepared) Native.sp_private_webview_cancel(Id);
            if (windowsMaskPrepared) Native.sp_webview_cancel_alpha_mask(Id);
            if (hostDownloadsPrepared) Native.CancelHostBrowserDownloads(Id);
            if (!shellCreated) ReleaseHostBrowserDownloads();
            if (browserDownloadPolicyPrepared) CancelBrowserDownloadPolicy();
            if (macTabbingPrepared) Native.sp_mac_tabbing_cancel(Id);
            if (macTitleBarPrepared) Native.sp_mac_title_bar_cancel(Id);
            if (macTrafficLightsPrepared) Native.sp_mac_traffic_lights_cancel(Id);
            if (macShadowPrepared) Native.sp_window_shadow_cancel(Id);
            CancelMacInactiveScheduling();
            if (macFullscreenEscapePrepared) Native.sp_mac_fullscreen_escape_cancel(Id);
            if (macWindowLevelPrepared) Native.sp_mac_window_level_cancel(Id);
            if (macMinimumFontSizePrepared) Native.sp_mac_minimum_font_size_cancel(Id);
            if (macSwipeNavigationPrepared) Native.sp_window_mac_swipe_navigation_cancel(Id);
            if (macMagnificationPrepared) Native.sp_mac_magnification_cancel(Id);
            CancelMacFirstMouse();
            CancelMacLinkPreview();
            CancelMacNotch();
        }
    }

    internal bool CanNavigate(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && Permitted(uri) &&
        !(WebOrigin.Matches(uri, BaseUri) && uri.AbsolutePath.StartsWith(Document.UploadPrefix, StringComparison.Ordinal));

    private bool Permitted(Uri uri) => Options.Remote is null
        ? uri.Scheme == BaseUri.Scheme && WebOrigin.Matches(uri, BaseUri)
            && !uri.AbsolutePath.StartsWith(BinaryAssets.Prefix, StringComparison.Ordinal)
            && (!Options.DisplayOnly || uri.UserInfo.Length == 0 &&
                uri.PathAndQuery == new Uri(BaseUri, Options.Page).AbsolutePath)
        : uri.Scheme == "https" && uri.Host.Length > 0 && uri.Host is not ("sharpite.localhost" or "sharpite-assets.localhost") &&
            !ResourceScheme.IsResourceHost(uri.IdnHost);

    internal void Committed(string url)
    {
        // Policy decisions can be cancelled or stay within the same document.
        // Only a committed replacement owns a new bridge and Razor host.
        EndDocument();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !Permitted(uri)) return;
        LoadFailed = false;
        location = uri;
        razor.Host = components?.Invoke(this);
    }

    internal void NavigationFailed(bool provisional)
    {
        if (provisional && location is not null) return;
        LoadFailed = true;
        EndDocument();
    }

    internal void Loaded(string url)
    {
        if (location is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && WebOrigin.Matches(uri, location))
        {
            QueueStateChange();
            if (Options.InspectOnLoad && !inspectorRequested)
            {
                inspectorRequested = true;
                if (app.Chromium is { } browser) browser.Send(BrowserCommand.Inspect, Id);
                else if (Native.sp_extra(Id, Feature.DevTools, 1, "") == 0)
                    app.Report(new("devtools", "Webview inspector is unavailable.", Name));
            }
            app.Ready(this);
        }
    }

    internal void EndDocument()
    {
        if (hasMaximizeRegion) SetMaximizeRegion(default);
        location = null;
        var oldDocument = document;
        var oldHost = razor.Host;
        document = null;
        fileDragDocument = null;
        ReleaseDocumentCursorGrab(oldDocument);
        RestoreDocumentCursorAppearance(oldDocument);
        if (isolation is { } current)
        {
            isolation = null;
            app.Retire(current.EndAsync());
        }
        razor.Host = null;
        contextMenu = null;
        if (oldDocument is not null)
        {
            pendingLaunches.Clear();
            app.ReleaseShortcuts(oldDocument);
            app.Retire(oldDocument.EndAsync());
        }
        if (oldHost is not null) app.Retire(DisposeHostAsync(oldHost));

        static async Task DisposeHostAsync(IComponentHost host) => await host.DisposeAsync().ConfigureAwait(false);
    }

    private void SetMaximizeRegion(MaximizeRegion bounds)
    {
        if (!OperatingSystem.IsWindows()) return;
        hasMaximizeRegion = bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
        Native.sp_maximize_region(Id, bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, bounds.Toggle ? 1 : 0);
    }

    internal void MaximizeHover(string state)
    {
        if (hasMaximizeRegion) document?.Send(new("maximize-hover", state));
    }

    internal void Receive(string text, string source)
    {
        if (Options.DisplayOnly || PageJavaScriptDisabled || location is null ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) || !WebOrigin.Matches(uri, location)) return;
        HashSet<string>? grants = null;
        if (Options.Remote is not null && ((OperatingSystem.IsLinux() && app.Chromium is null) ||
            !Options.Grants.TryGetValue(WebOrigin.Key(uri), out grants))) return;
        if (BridgeScript.ReadMessage(text, secret) is not { DocumentId: { } documentId } message) return;
        if (message.Kind == "hello" && document is null)
        {
            document = new(app.Services, app.Exports, grants, documentId, app.Post,
                data =>
                {
                    if (app.Chromium is { } browser) browser.Send(BrowserCommand.Send, Id, text: data);
                    else Native.sp_send(Id, data);
                }, owner: this, useBinaryAssets: hasBinaryAssetOrigin, useBinaryUploads: UseBinaryUploads,
                allowAppBindings: !Options.IsUpdateWindow);
            if (Options.IpcWorker is { } worker)
            {
                var active = document;
                isolation = new(worker, Name, BindingOrigin, app.DispatchAsync, Deliver, active.RejectIsolated,
                    () => app.Report(new("isolation", "The IPC isolation worker failed. Further messages are denied.", Name)));
            }
            if (IsLocalDesktopPage) document.UpdateBorderlessControls(IsBorderless);
            return;
        }
        if (document is null || document.Id != message.DocumentId) return;
        if (Diagnostics.Enabled) Console.WriteLine($"Sharpite {Name} received {message.Kind} ({text.Length} chars)");
        if (isolation is not null) isolation.Receive(uri, message, text.Length);
        else Deliver(uri, message);
    }

    private void Deliver(Uri uri, Envelope message)
    {
        if (document is null || document.Id != message.DocumentId) return;
        if (message.Kind == "window" && IsLocalDesktopPage && IsBorderless)
        {
            switch (message.Name)
            {
                case "maximize-region" when OperatingSystem.IsWindows():
                    try { SetMaximizeRegion(message.Data?.Deserialize(BridgeJson.Default.MaximizeRegion) ?? default); }
                    catch (JsonException) { SetMaximizeRegion(default); }
                    break;
                case "drag": Native.sp_window_action(Id, WindowAction.Drag); break;
                case "minimize": Minimize(); break;
                case "maximize": Maximize(); break;
                case "restore": Restore(); break;
                case "toggle-maximize": ToggleMaximize(); break;
                case "close": Close(); break;
            }
        }
        else if (message.Kind == "clientError" && app.FrontendDiagnostics && Options.Remote is null &&
            message.Data is { ValueKind: JsonValueKind.String } error)
        {
            var detail = error.GetString()!;
            app.Report(new("frontend", detail[..Math.Min(detail.Length, 2048)], Name));
        }
        else if (message.Kind == "razor" && message.Data is { ValueKind: JsonValueKind.String } data)
            razor.Host?.Receive(uri, data.GetString()!);
        else document.Receive(message);
    }

    internal void SendComponentMessage(IComponentHost sender, string value) => razor.Send(sender, "razor", value);
    internal void NavigateComponent(IComponentHost sender, Uri uri)
    {
        if (!WebOrigin.Matches(uri, BaseUri)) throw new InvalidOperationException("Razor navigation must stay local.");
        razor.Send(sender, "navigate", uri.AbsoluteUri);
    }

    internal byte[]? ReadAsset(string key) => app.Assets.Read(key.TrimStart('/'));
    internal bool AcceptsAssetMiddleware => !Options.DisplayOnly && Options.Remote is null;
    internal bool OwnsAssetOrigin(Uri uri) => Options.Remote is null &&
        uri.UserInfo.Length == 0 && WebOrigin.Matches(BaseUri, uri);

    internal Asset ServeAppAsset(Uri uri) => app.Assets.Serve(uri, componentAssets);

    internal Task<HttpResponseMessage>? ForwardDevelopmentAsset(HttpRequestMessage request, CancellationToken token) =>
        app.Assets.ForwardDevelopmentAsset(request, BaseUri, token);

    internal Asset Serve(AssetStore assets, Uri uri)
    {
        if (uri.AbsolutePath.StartsWith(Document.UploadPrefix, StringComparison.Ordinal)) return Asset.Missing;
        if (uri.AbsolutePath.StartsWith(BinaryAssets.Prefix, StringComparison.Ordinal))
            return hasBinaryAssetOrigin && WebOrigin.Matches(BaseUri, uri) && uri.Query.Length == 0 && uri.UserInfo.Length == 0
                ? document?.ReadBinaryAsset(uri.AbsolutePath[BinaryAssets.Prefix.Length..]) ?? Asset.Missing : Asset.Missing;
        var result = Options.Remote is null && WebOrigin.Matches(BaseUri, uri)
            ? assets.Serve(uri, componentAssets) : Asset.Missing;
        if (Diagnostics.Enabled) Console.WriteLine($"Sharpite {uri.AbsolutePath} {result.Status} {result.Bytes.Length} B");
        return result;
    }

    internal Asset ServeFileAsset(Uri uri, string method, string? range, string? requestOrigin)
    {
        if (!Options.FileAssetsAllowed || !IsLocalDesktopPage || document is not { } current ||
            !WebOrigin.Matches(uri, new Uri(FileAssetOrigin))) return FileAssets.Response(404);
        string? origin = string.IsNullOrEmpty(requestOrigin) ? null : requestOrigin;
        if (origin is not null && !ResourceScheme.MatchesPageOrigin(BaseUri, origin)) return FileAssets.Response(404);
        return current.FileAssets.Serve(FileAssets.Token(uri), method, range, origin);
    }

    internal bool AcceptBinaryUpload(Uri uri, Func<int, byte[]?> read)
    {
        if (!UseBinaryUploads || !WebOrigin.Matches(BaseUri, uri) || uri.Query.Length != 0 ||
            uri.UserInfo.Length != 0 || !uri.AbsolutePath.StartsWith(Document.UploadPrefix, StringComparison.Ordinal))
            return false;
        return document?.AcceptBinaryUpload(uri.AbsolutePath[Document.UploadPrefix.Length..], read) == true;
    }
    /// <summary>Shows and focuses the window on the UI thread.</summary>
    public void Show() => app.Dispatch(() => Native.sp_show(Id));
    /// <summary>Hides the window without destroying its document.</summary>
    public void Hide() => app.Dispatch(() => Native.sp_hide(Id));
    /// <summary>Minimizes this window without closing the current document.</summary>
    public void Minimize() => app.Dispatch(() => Native.sp_window_action(Id, WindowAction.Minimize));
    /// <summary>Maximizes this window within the available desktop area.</summary>
    public void Maximize() => app.Dispatch(() => Native.sp_window_action(Id, WindowAction.Maximize));
    /// <summary>Restores this window from its minimized or maximized state.</summary>
    public void Restore() => app.Dispatch(() => Native.sp_window_action(Id, WindowAction.Restore));
    /// <summary>Switches this window between its normal and maximized sizes.</summary>
    public void ToggleMaximize() => app.Dispatch(() => Native.sp_window_action(Id, WindowAction.ToggleMaximize));
    /// <summary>Requests that the window close. Main-window tray behavior may hide it instead.</summary>
    public void Close() => app.Post(() => Native.sp_close(Id));
    /// <summary>Asks the browser to navigate without changing the window's trust boundary or grants.</summary>
    /// <param name="page">A root-relative app path for local windows or an absolute HTTPS URL for remote windows.</param>
    /// <exception cref="ArgumentException">The destination violates the window's navigation policy.</exception>
    public void Navigate(string page)
    {
        var target = NavigationTarget(page);
        app.Dispatch(() =>
        {
            if (app.Chromium is { } browser) browser.Send(BrowserCommand.Navigate, Id, text: target);
            else Control(WindowControl.Navigate, text: target);
        });
    }

    internal string NavigationTarget(string page)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(page);
        if (page.Length > 65536 || page.Any(char.IsControl) || page.Contains('\\'))
            throw new ArgumentException("Invalid navigation target.", nameof(page));
        Uri target;
        if (Options.Remote is not null) target = WebOrigin.Parse(page);
        else if (page[0] == '/' && !page.StartsWith("//", StringComparison.Ordinal) &&
            Uri.TryCreate(BaseUri, page, out var local)) target = local;
        else throw new ArgumentException("Use a root-relative app path.", nameof(page));
        if (!CanNavigate(target.AbsoluteUri))
            throw new ArgumentException("The window cannot navigate to this address.", nameof(page));
        return target.AbsoluteUri;
    }

    /// <summary>Reloads the current document.</summary>
    public void Reload() => app.Dispatch(() =>
    {
        if (app.Chromium is { } browser) browser.Send(BrowserCommand.Reload, Id);
        else Native.sp_reload(Id);
    });
    /// <summary>Shows a native alert on the UI thread.</summary>
    /// <param name="title">Alert title.</param>
    /// <param name="text">Alert body.</param>
    public void Alert(string title, string text) => app.Post(() => Native.sp_alert(Id, title, text));
    /// <summary>Emits an event to this window if its current document is subscribed and permitted.</summary>
    /// <typeparam name="T">Generated event payload type.</typeparam>
    /// <param name="payload">Event data.</param>
    /// <returns>A task that completes after dispatch.</returns>
    public Task EmitAsync<T>(T payload) where T : IEvent
    {
        var target = document;
        return app.DispatchAsync(() => target?.Emit(payload));
    }
    internal void Emit<T>(T payload) where T : IEvent => document?.Emit(payload);

    /// <summary>Requests a result from a handler in this window’s current document.</summary>
    /// <typeparam name="TResult">The expected frontend response type.</typeparam>
    /// <param name="request">Generated request payload.</param>
    /// <param name="cancellationToken">Cancels the pending request.</param>
    /// <param name="timeout">Maximum wait; defaults to 30 seconds.</param>
    /// <returns>The frontend handler’s response.</returns>
    /// <exception cref="InvalidOperationException">There is no connected document or the frontend handler fails.</exception>
    /// <exception cref="UnauthorizedAccessException">The document is not permitted to receive the request.</exception>
    /// <exception cref="TimeoutException">The response does not arrive before the timeout.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is outside the supported timer range.</exception>
    /// <exception cref="OperationCanceledException">The request is cancelled or the document ends.</exception>
    public async Task<TResult> RequestAsync<TResult>(IRequest<TResult> request,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        var target = document ?? throw new InvalidOperationException("No connected document.");
        Task<TResult>? result = null;
        await app.DispatchAsync(() =>
        {
            if (target != document) throw new OperationCanceledException("The document was replaced.");
            result = target.RequestAsync(request, timeout ?? TimeSpan.FromSeconds(30), cancellationToken);
        }).ConfigureAwait(false);
        return await result!.ConfigureAwait(false);
    }
}
