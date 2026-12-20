using System.Net;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    private readonly string? updateWindowScheme;
    private readonly HashSet<string> promptedUpdateVersions = new(StringComparer.Ordinal);

    /// <summary>Opens or focuses Sharpite's built-in software updater.</summary>
    /// <returns>A task that completes when the window opens or receives focus.</returns>
    /// <remarks>Configure <see cref="SharpiteBuilder.UseUpdateFeed"/> before calling this method on a running app.</remarks>
    public Task ShowUpdateWindowAsync() => DispatchAsync(() => OpenUpdateWindow());

    private void OpenUpdateWindow(AppUpdate? release = null)
    {
        if (updateWindowScheme is null) throw new InvalidOperationException("Configure an update feed before opening the updater.");
        var existing = windows.Values.FirstOrDefault(window => window.Options.IsUpdateWindow);
        if (existing is not null)
        {
            if (release is null) existing.Show();
            return;
        }

        var name = "sharpite-updater";
        while (TryGetWindow(name, out _)) name += "-window";
        var options = new WindowOptions(name) { IsUpdateWindow = true, InitialUpdate = release };
        options.Title("Software Update").Size(488, 428)
            .NavigateResource(updateWindowScheme)
            .AllowDesktop(DesktopAccess.AppInfo | DesktopAccess.Window | DesktopAccess.UpdaterCheck | DesktopAccess.UpdaterInstall);
        Create(options);
        if (release is not null) promptedUpdateVersions.Add(release.Version);
    }

    private string RegisterUpdateWindow()
    {
        var name = "sharpite-updater";
        if (resourceSchemes.ContainsKey(name)) name += "-" + Guid.NewGuid().ToString("N");
        resourceSchemes.Add(name, UpdateWindowAsset);
        return name;
    }

    internal static ValueTask<HttpResponseMessage> UpdateWindowAsset(Window window, HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!window.Options.IsUpdateWindow || request.RequestUri is not { } uri ||
            !window.OwnsAssetOrigin(uri) || uri.Query.Length != 0)
            return ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            return ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
        var (name, mime) = uri.AbsolutePath switch
        {
            "/" => ("index.html", "text/html"),
            "/updater.css" => ("updater.css", "text/css"),
            "/updater.js" => ("updater.js", "text/javascript"),
            _ => (null, null)
        };
        if (name is null) return ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var stream = typeof(SharpiteApp).Assembly.GetManifestResourceStream("Sharpite.Updater." + name)
            ?? throw new InvalidOperationException("The update window assets are missing.");
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new(mime!, "utf-8");
        response.Content.Headers.ContentLength = stream.Length;
        response.Headers.TryAddWithoutValidation("Content-Security-Policy",
            "default-src 'none'; script-src 'self'; style-src 'self'; base-uri 'none'; form-action 'none'");
        return ValueTask.FromResult(response);
    }

    private async Task CheckForUpdatesPeriodicallyAsync(DesktopUpdater updater, TimeSpan interval, CancellationToken token)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (windows.Values.Any(window => window.Options.IsUpdateWindow)) continue;
                try
                {
                    if (await updater.Feed.CheckAsync(token).ConfigureAwait(false) is not { } release) continue;
                    await DispatchAsync(() =>
                    {
                        if (!token.IsCancellationRequested && !promptedUpdateVersions.Contains(release.Version))
                            OpenUpdateWindow(release);
                    }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                        Post(() => Report(new("update.check", "The scheduled update check failed.", Exception: ex)));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
