namespace Sharpite;

public sealed partial class SharpiteApp
{
    private sealed class AssetWork
    {
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task Task { get; set; } = Task.CompletedTask;
    }

    private readonly Dictionary<(int Window, int Ticket), AssetWork> assetRequests = [];
    internal AssetRequestHandler? AssetHandler { get; }
    internal bool InterceptAssets => AssetHandler is not null;

    internal void BeginAssetRequest(int id, int ticket, string url, string method, string headers, byte[] body,
        Action<Asset> complete)
    {
        if (!windows.TryGetValue(id, out var window) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            method.Length is 0 or > 32 || headers.Length > AssetMiddleware.HeaderLimit)
        {
            complete(AssetStatus(404));
            return;
        }
        var resource = FindResourceHandler(uri);
        bool ownOrigin = window.OwnsAssetOrigin(uri);
        if (resource is null ? !ownOrigin : !window.AcceptsAssetMiddleware)
        {
            complete(AssetStatus(404));
            return;
        }
        bool framework = AssetMiddleware.IsFrameworkPath(uri);
        bool upstreamFramework = framework && resource is null && InterceptAssets && Assets.DevServer is not null &&
            window.AcceptsAssetMiddleware && !Uri.UnescapeDataString(uri.AbsolutePath).StartsWith("/_sharpite/", StringComparison.Ordinal);
        if (!window.AcceptsAssetMiddleware || framework && !upstreamFramework)
        {
            var asset = !ownOrigin ? AssetStatus(404) :
                method == "GET" ? window.Serve(Assets, uri) : AssetStatus(405);
            complete(asset with { Headers = asset.Headers ??
                $"X-Content-Type-Options: nosniff\r\nContent-Security-Policy: {AssetMiddleware.AssetCsp}\r\n" });
            return;
        }
        var handler = upstreamFramework ? AssetMiddleware.ForwardFrameworkAsset :
            resource ?? (InterceptAssets ? AssetHandler : null);
        if (handler is null)
        {
            complete(AssetStatus(404));
            return;
        }
        if (assetRequests.Count >= 64)
        {
            complete(AssetStatus(503));
            return;
        }
        var key = (id, ticket);
        var work = new AssetWork();
        CancellationToken? stagingLifetime = OperatingSystem.IsWindows() && Backend == WebViewBackend.System ? stopped.Token : null;
        assetRequests.Add(key, work);
        work.Task = Task.Run(async () =>
        {
            var token = work.Cancellation.Token;
            Asset? result = null;
            bool sent = false;
            try
            {
                using var request = AssetMiddleware.ReadRequest(uri, method, headers, body);
                Exception? error = null;
                try
                {
                    if (resource is not null)
                        result = await ResourceScheme.HandleRequest(window, request, handler, token, stagingLifetime).ConfigureAwait(false);
                    else
                    {
                        var response = await handler(window, request, token).ConfigureAwait(false);
                        result = await AssetMiddleware.ReadResponse(response, method == "HEAD", token,
                            stagingLifetime: stagingLifetime).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    result = AssetStatus(500);
                    error = ex;
                }
                await DispatchAsync(() =>
                {
                    if (assetRequests.GetValueOrDefault(key) != work) return;
                    if (result.Body is HttpAssetBody pending) pending.AttachRequestCancellation(work.Cancellation);
                    complete(result);
                    sent = true;
                    if (error is not null) Report(new(resource is null ? "asset middleware" : "resource scheme",
                        "An app asset request failed.", window.Name, error));
                }).ConfigureAwait(false);
                if (sent && result.Body is HttpAssetBody stream)
                    await stream.Completion.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || stopped.IsCancellationRequested) { }
            catch (InvalidOperationException) when (!running || quitting) { }
            finally
            {
                if (result?.Body is HttpAssetBody stream)
                {
                    stream.Dispose();
                    await stream.Completion.ConfigureAwait(false);
                }
                else if (!sent) result?.Body?.Dispose();
                Post(() =>
                {
                    if (assetRequests.GetValueOrDefault(key) != work) return;
                    assetRequests.Remove(key);
                    work.Cancellation.Dispose();
                });
            }
        });
    }

    internal void CancelAssetRequest(int window, int ticket)
    {
        if (assetRequests.Remove((window, ticket), out var work)) Retire(CancelAssetWork(work));
    }

    private void CancelAssetRequests(int? window = null)
    {
        foreach (var key in assetRequests.Keys.Where(key => window is null || key.Window == window).ToArray())
            CancelAssetRequest(key.Window, key.Ticket);
    }

    private static async Task CancelAssetWork(AssetWork work)
    {
        using var source = work.Cancellation;
        await Task.WhenAll(source.CancelAsync(), work.Task).ConfigureAwait(false);
    }

    private static Asset AssetStatus(int status) =>
        new(status, "text/plain", []) { Headers = "Content-Length: 0\r\nX-Content-Type-Options: nosniff\r\n" };
}
