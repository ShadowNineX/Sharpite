using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Sharpite;

internal interface IComponentHost : IAsyncDisposable
{
    void Receive(Uri uri, string message);
    byte[]? ReadAsset(string path);
}

/// <summary>Represents an open native window and its current document.</summary>
public sealed class Window
{
    private readonly SharpiteApp app;
    private readonly Func<Window, IComponentHost>? components;
    private readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private Document? document;
    private Uri? location;
    private IComponentHost? razor;
    internal Uri BaseUri { get; }
    internal int Id { get; }
    internal WindowOptions Options { get; }
    /// <summary>Gets the configured window name.</summary>
    public string Name => Options.Name;
    /// <summary>Gets the app root service provider. Scoped services should be resolved from an explicit scope.</summary>
    public IServiceProvider Services => app.Services;

    internal Window(SharpiteApp app, int id, WindowOptions options, Func<Window, IComponentHost>? components)
    {
        this.app = app;
        Id = id;
        Options = options;
        this.components = options.Remote is null ? components : null;
        BaseUri = app.Assets.DevServer ?? new Uri(OperatingSystem.IsWindows()
            ? "https://sharpite.localhost/" : "sharpite://localhost/");
    }

    internal void Create()
    {
        var uri = Options.Remote ?? new Uri(BaseUri, Options.Page);
        var origins = Options.Remote is null ? [BaseUri.GetLeftPart(UriPartial.Authority)] :
            Options.Grants.Keys.Where(_ => !OperatingSystem.IsLinux())
                .Select(origin => new Uri(origin).GetLeftPart(UriPartial.Authority)).ToArray();
        using var js = new StreamReader(typeof(Window).Assembly.GetManifestResourceStream("Sharpite.Bridge")!);
        var allowed = string.Join(" || ", origins.Select(origin =>
            "location.protocol + '//' + location.host === " + JsonSerializer.Serialize(origin, BridgeJson.Default.String)));
        var script = js.ReadToEnd().Replace("SHARPITE_ALLOWED", allowed.Length > 0 ? $"({allowed})" : "false")
            .Replace("SHARPITE_TRACE", Diagnostics.Enabled && Options.Remote is null ? "true" : "false")
            .Replace("%%secret%%", secret).Replace("SHARPITE_RAZOR", components is null ? "false" : "true");
        if (Native.sp_create(Id, Options.Caption, Options.Width, Options.Height, uri.AbsoluteUri, script) == 0)
            throw new InvalidOperationException($"Could not create window '{Name}'. Check your system browser runtime.");
    }

    internal bool Navigate(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (Options.Remote is null ? !WebOrigin.Matches(uri, BaseUri) :
            uri.Scheme != "https" || WebOrigin.Matches(uri, BaseUri)) return false;
        EndDocument();
        location = uri;
        razor = components?.Invoke(this);
        return true;
    }

    internal void Loaded(string url)
    {
        if (location is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && WebOrigin.Matches(uri, location))
            app.Ready(this);
    }

    internal void EndDocument()
    {
        location = null;
        if (document is not null) app.Retire(document.EndAsync());
        document = null;
        if (razor is not null) app.Retire(razor.DisposeAsync().AsTask());
        razor = null;
    }

    internal void Receive(string text, string source)
    {
        if (location is null || text.Length > 2_000_000 ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) || !WebOrigin.Matches(uri, location)) return;
        HashSet<string>? grants = null;
        if (Options.Remote is not null && (OperatingSystem.IsLinux() ||
            !Options.Grants.TryGetValue(WebOrigin.Key(uri), out grants))) return;
        Envelope? message;
        try { message = JsonSerializer.Deserialize(text, BridgeJson.Default.Envelope); }
        catch (JsonException) { return; }
        if (message?.Secret != secret || message.DocumentId is not { Length: > 0 and < 96 } || message.Name is null) return;
        if (message.Kind == "hello" && document is null)
        {
            document = new(app.Services, app.Exports, grants, message.DocumentId, app.Post,
                data => Native.sp_send(Id, data));
            return;
        }
        if (document is null || document.Id != message.DocumentId) return;
        if (Diagnostics.Enabled) Console.WriteLine($"Sharpite {Name} received {message.Kind} ({text.Length} chars)");
        if (message.Kind == "clientError" && Diagnostics.Enabled)
            Console.Error.WriteLine("Sharpite script: " + message.Data?.GetString());
        else if (message.Kind == "razor" && message.Data is { ValueKind: JsonValueKind.String } data)
            razor?.Receive(uri, data.GetString()!);
        else document.Receive(message);
    }

    internal void SendComponentMessage(string value) => SendInternal("razor", value);
    internal void NavigateComponent(Uri uri)
    {
        if (!WebOrigin.Matches(uri, BaseUri)) throw new InvalidOperationException("Razor navigation must stay local.");
        SendInternal("navigate", uri.AbsoluteUri);
    }
    private void SendInternal(string kind, string value)
    {
        var target = document;
        app.Dispatch(() => target?.Send(new(kind, Data: JsonSerializer.SerializeToElement(value, BridgeJson.Default.String))));
    }

    internal byte[]? ReadAsset(string key) => app.Assets.Read(key.TrimStart('/'));
    internal Asset Serve(Uri uri)
    {
        var result = Options.Remote is null && WebOrigin.Matches(BaseUri, uri)
            ? app.Assets.Serve(uri, key => razor?.ReadAsset(key)) : Asset.Missing;
        if (Diagnostics.Enabled) Console.WriteLine($"Sharpite {uri.AbsolutePath} {result.Status} {result.Bytes.Length} B");
        return result;
    }
    /// <summary>Shows and focuses the window on the UI thread.</summary>
    public void Show() => app.Dispatch(() => Native.sp_show(Id));
    /// <summary>Hides the window without destroying its document.</summary>
    public void Hide() => app.Dispatch(() => Native.sp_hide(Id));
    /// <summary>Requests that the window close. Main-window tray behavior may hide it instead.</summary>
    public void Close() => app.Post(() => Native.sp_close(Id));
    /// <summary>Reloads the current document.</summary>
    public void Reload() => app.Dispatch(() => Native.sp_reload(Id));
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
    public Task EmitAsync<T>(T payload) where T : IEvent => app.DispatchAsync(() => Emit(payload));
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
    /// <exception cref="OperationCanceledException">The request is cancelled or the document ends.</exception>
    public async Task<TResult> RequestAsync<TResult>(IRequest<TResult> request,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        Task<TResult>? result = null;
        await app.DispatchAsync(() => result = (document ?? throw new InvalidOperationException("No connected document."))
            .RequestAsync(request, timeout ?? TimeSpan.FromSeconds(30), cancellationToken)).ConfigureAwait(false);
        return await result!.ConfigureAwait(false);
    }
}
