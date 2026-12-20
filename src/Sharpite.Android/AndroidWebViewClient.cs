using Android.Graphics;
using Android.Webkit;
using AndroidUri = global::Android.Net.Uri;

namespace Sharpite.Android;

internal sealed class AndroidWebViewClient(EmbeddedWebView bridge, Action<string> onFailure) : WebViewClient
{
    private static readonly AndroidUri TargetOrigin = AndroidUri.Parse(EmbeddedWebView.Origin.AbsoluteUri)!;
    private WebMessagePort? channel;
    private string? pendingPage;

    public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request) =>
        request?.IsForMainFrame != true || !CanNavigate(request.Url?.ToString());

    public override WebResourceResponse ShouldInterceptRequest(WebView? view, IWebResourceRequest? request)
    {
        var method = request?.Method;
        var asset = method is "GET" or "HEAD" && Uri.TryCreate(request?.Url?.ToString(), UriKind.Absolute, out var uri)
            ? bridge.Serve(uri) : Asset.Missing;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Security-Policy"] = EmbeddedWebView.ContentSecurityPolicy,
            ["X-Content-Type-Options"] = "nosniff",
            ["Cache-Control"] = "no-store"
        };
        var bytes = method == "HEAD" ? [] : asset.Bytes;
        var encoding = asset.Mime.StartsWith("text/", StringComparison.Ordinal) ? "utf-8" : null;
        return new(asset.Mime, encoding, asset.Status, asset.Status == 200 ? "OK" : "Not Found",
            headers, new MemoryStream(bytes, writable: false));
    }

    public override void OnPageStarted(WebView? view, string? url, Bitmap? favicon)
    {
        Disconnect();
        if (CanNavigate(url)) pendingPage = url;
        else view?.StopLoading();
    }

    public override void OnPageFinished(WebView? view, string? url)
    {
        if (view is null || url != pendingPage || !CanNavigate(view.Url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || channel is not null)
            return;

        var ports = view.CreateWebMessageChannel();
        if (ports is not [var host, var page]) return;
        channel = host;
        using (page)
        {
            try
            {
                var connection = bridge.Connect(uri, text =>
                {
                    using var message = new WebMessage(text);
                    host.PostMessage(message);
                });
                if (connection is null)
                {
                    page.Close();
                    Disconnect();
                    return;
                }
                host.SetWebMessageCallback(new PortCallback(connection));
                using var transfer = new WebMessage(bridge.PortMessage, [page]);
                view.PostWebMessage(transfer, TargetOrigin);
            }
            catch (Java.Lang.IllegalStateException)
            {
                Disconnect();
                onFailure("Sharpite could not connect to this page.");
            }
        }
    }

    public override bool OnRenderProcessGone(WebView? view, RenderProcessGoneDetail? detail)
    {
        onFailure("The Android WebView stopped unexpectedly. Reopen this activity to try again.");
        return true;
    }

    internal void Disconnect()
    {
        pendingPage = null;
        bridge.Disconnect();
        if (channel is not { } old) return;
        channel = null;
        using (old) old.Close();
    }

    private bool CanNavigate(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && bridge.CanNavigate(uri);

    private sealed class PortCallback(EmbeddedWebView.Connection connection) : WebMessagePort.WebMessageCallback
    {
        public override void OnMessage(WebMessagePort? port, WebMessage? message)
        {
            if (message?.Data is { } text) connection.Receive(text);
        }
    }
}
