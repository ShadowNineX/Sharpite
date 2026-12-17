using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Sharpite;

// Mirrors sp_window_command in native/include/sharpite.hpp.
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
    private readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private volatile Document? document;
    private Uri? location;
    private readonly ComponentChannel razor;
    private bool hasMaximizeRegion;
    internal Uri BaseUri { get; }
    internal int Id { get; }
    internal bool LoadFailed { get; private set; }
    internal WindowOptions Options { get; }
    /// <summary>Gets the configured window name.</summary>
    public string Name => Options.Name;
    /// <summary>Gets the app root service provider. Scoped services should be resolved from an explicit scope.</summary>
    public IServiceProvider Services => app.Services;

    internal Window(SharpiteApp app, int id, WindowOptions options, Func<Window, IComponentHost>? components, Uri? developmentServer)
    {
        this.app = app;
        Id = id;
        Options = options;
        razor = new(app.Dispatch, message => document?.Send(message));
        this.components = options.Remote is null && !options.DisplayOnly ? components : null;
        // A browser can preload framework scripts before Committed creates the document's renderer.
        if (this.components is not null) componentAssets = Services.GetService<IComponentAssets>();
        BaseUri = developmentServer ?? new Uri(OperatingSystem.IsWindows() || app.Backend == WebViewBackend.Chromium
            ? "https://sharpite.localhost/" : "sharpite://localhost/");
    }

    internal (string Script, string[] Origins) BuildBridge()
    {
        if (Options.DisplayOnly) return ("", []);
        string[] origins = Options.Remote is null ? [BaseUri.GetLeftPart(UriPartial.Authority)] :
            Options.Grants.Keys.Where(_ => !OperatingSystem.IsLinux() || app.Chromium is not null)
                .Select(origin => new Uri(origin).GetLeftPart(UriPartial.Authority)).ToArray();
        using var js = new StreamReader(typeof(Window).Assembly.GetManifestResourceStream("Sharpite.Bridge")!);
        var allowed = string.Join(" || ", origins.Select(origin =>
            "location.protocol + '//' + location.host === " + JsonSerializer.Serialize(origin, BridgeJson.Default.String)));
        var script = js.ReadToEnd().Replace("SHARPITE_ALLOWED", allowed.Length > 0 ? $"({allowed})" : "false")
            .Replace("SHARPITE_BORDERLESS", Options.Frameless && Options.Remote is null ? "true" : "false")
            .Replace("SHARPITE_TRACE", app.FrontendDiagnostics && Options.Remote is null ? "true" : "false")
            .Replace("%%secret%%", secret).Replace("SHARPITE_RAZOR", components is null ? "false" : "true");
        return (script, origins);
    }

    internal Action? CreateShell()
    {
        if (app.Chromium is not null && Options.Transparent)
            throw new PlatformNotSupportedException("Transparent windows require the System backend.");
        var uri = Options.Remote ?? new Uri(BaseUri, Options.Page);
        var (script, origins) = BuildBridge();
        if (Native.sp_create_window(Id, Options.Caption, Options.Width, Options.Height, uri.AbsoluteUri, script,
            Options.Transparent ? 1 : 0, Options.Frameless ? 1 : 0, ProfileKey, Options.FrameTheme) == 0)
            throw new InvalidOperationException($"Could not create window '{Name}'. Check your desktop runtime.");
        // A failed menu or window option can still tear down the native parent.
        // Defer creating the cross-process child until shell setup has succeeded.
        return app.Chromium is { } browser ? () => browser.Open(this, uri, script, origins) : null;
    }

    internal bool CanNavigate(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && Permitted(uri);

    private bool Permitted(Uri uri) => Options.Remote is null
        ? uri.Scheme == BaseUri.Scheme && WebOrigin.Matches(uri, BaseUri)
            && (!Options.DisplayOnly || uri.UserInfo.Length == 0 &&
                uri.PathAndQuery == new Uri(BaseUri, Options.Page).AbsolutePath)
        : uri.Scheme == "https" && uri.Host.Length > 0 && uri.Host != "sharpite.localhost";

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
        if (Options.DisplayOnly || location is null || text.Length > 2_000_000 ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) || !WebOrigin.Matches(uri, location)) return;
        HashSet<string>? grants = null;
        if (Options.Remote is not null && ((OperatingSystem.IsLinux() && app.Chromium is null) ||
            !Options.Grants.TryGetValue(WebOrigin.Key(uri), out grants))) return;
        Envelope? message;
        try { message = JsonSerializer.Deserialize(text, BridgeJson.Default.Envelope); }
        catch (JsonException) { return; }
        if (message?.Secret != secret || message.DocumentId is not { Length: > 0 and < 96 } || message.Name is null) return;
        if (message.Kind == "hello" && document is null)
        {
            document = new(app.Services, app.Exports, grants, message.DocumentId, app.Post,
                data =>
                {
                    if (app.Chromium is { } browser) browser.Send(BrowserCommand.Send, Id, text: data);
                    else Native.sp_send(Id, data);
                }, owner: this);
            return;
        }
        if (document is null || document.Id != message.DocumentId) return;
        if (Diagnostics.Enabled) Console.WriteLine($"Sharpite {Name} received {message.Kind} ({text.Length} chars)");
        if (message.Kind == "window" && Options.Remote is null && Options.Frameless)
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
    internal Asset Serve(AssetStore assets, Uri uri)
    {
        var result = Options.Remote is null && WebOrigin.Matches(BaseUri, uri)
            ? assets.Serve(uri, componentAssets) : Asset.Missing;
        if (Diagnostics.Enabled) Console.WriteLine($"Sharpite {uri.AbsolutePath} {result.Status} {result.Bytes.Length} B");
        return result;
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
    /// <summary>Shows a native file picker.</summary>
    /// <returns>The selected path, or <see langword="null"/> if cancelled.</returns>
    public async Task<string?> PickFileAsync()
    {
        string? path = null;
        await app.DispatchAsync(() => path = Native.PickFile(Id)).ConfigureAwait(false);
        return path;
    }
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
