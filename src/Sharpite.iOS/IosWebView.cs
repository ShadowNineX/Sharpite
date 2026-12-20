using System.Text.Json;
using Foundation;
using WebKit;

namespace Sharpite.iOS;

internal sealed class IosWebView : NSObject, IWKUrlSchemeHandler, IWKScriptMessageHandler
{
    internal static readonly Uri Origin = new("sharpite://app/");
    private const string HandlerName = "sharpite";
    private readonly EmbeddedWebView bridge;
    private readonly Navigation navigation;
    private EmbeddedWebView.Connection? connection;
    private string? transport;
    private WKNavigation? committed;
    private bool closed;

    internal IosWebView(EmbeddedWebView bridge, Action<string> onFailure)
    {
        this.bridge = bridge;
        navigation = new(this, onFailure);
        using var configuration = new WKWebViewConfiguration();
        configuration.SetUrlSchemeHandler(this, Origin.Scheme);
        configuration.UserContentController.AddScriptMessageHandler(this, HandlerName);
        View = new WKWebView(CoreGraphics.CGRect.Empty, configuration) { NavigationDelegate = navigation };
    }

    internal WKWebView View { get; }

    internal void Close()
    {
        if (closed) return;
        closed = true;
        Disconnect();
        View.StopLoading();
        View.NavigationDelegate = null;
        View.Configuration.UserContentController.RemoveScriptMessageHandler(HandlerName);
    }

    private void Disconnect()
    {
        connection = null;
        transport = null;
        committed = null;
        bridge.Disconnect();
    }

    [Export("webView:startURLSchemeTask:")]
    public void StartUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask task)
    {
        if (closed || webView.Handle != View.Handle || task.Request.Url is not { } address ||
            !Uri.TryCreate(address.AbsoluteString, UriKind.Absolute, out var uri))
        {
            using var domain = new NSString("Sharpite");
            using var error = new NSError(domain, 404, null);
            task.DidFailWithError(error);
            return;
        }

        var method = task.Request.HttpMethod;
        var asset = method is "GET" or "HEAD" ? bridge.Serve(uri) : Asset.Missing;
        using var headers = NSDictionary.FromObjectsAndKeys(
            new[] { asset.Mime, EmbeddedWebView.ContentSecurityPolicy, "nosniff", "no-store" },
            new[] { "Content-Type", "Content-Security-Policy", "X-Content-Type-Options", "Cache-Control" });
        using var response = new NSHttpUrlResponse(address, asset.Status, "HTTP/1.1", headers);
        task.DidReceiveResponse(response);
        if (method != "HEAD" && asset.Bytes.Length > 0)
        {
            using var data = NSData.FromArray(asset.Bytes);
            task.DidReceiveData(data);
        }
        task.DidFinish();
    }

    // Scheme tasks finish synchronously on the main thread, so there is no pending work to cancel.
    [Export("webView:stopURLSchemeTask:")]
    public void StopUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask task) { }

    [Export("userContentController:didReceiveScriptMessage:")]
    public void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
    {
        if (closed || connection is not { } active || transport is not { } token ||
            message.WebView?.Handle != View.Handle || !message.FrameInfo.MainFrame ||
            !CanNavigate(message.FrameInfo.Request.Url) || !CanNavigate(View.Url) ||
            message.Body is not NSString text || text.Length > 2_000_000 + token.Length + 1)
            return;

        var packet = text.ToString();
        if (packet.Length > token.Length + 1 && packet[token.Length] == ':' &&
            packet.AsSpan(0, token.Length).SequenceEqual(token))
            active.Receive(packet[(token.Length + 1)..]);
    }

    private bool CanNavigate(NSUrl? url) => TryPage(url, out _);

    private bool TryPage(NSUrl? url, out Uri page)
    {
        if (Uri.TryCreate(url?.AbsoluteString, UriKind.Absolute, out var candidate) && bridge.CanNavigate(candidate))
        {
            page = candidate;
            return true;
        }
        page = null!;
        return false;
    }

    private void Connect(WKNavigation finished, Action<string> onFailure)
    {
        if (closed || committed?.Handle != finished.Handle || connection is not null || !TryPage(View.Url, out var page)) return;
        var token = BridgeScript.CreateSecret();
        var tokenLiteral = Quote(token);
        connection = bridge.Connect(page, text =>
        {
            if (transport == token)
                View.EvaluateJavaScript($"globalThis.__sharpiteIosReceive?.({tokenLiteral}, {Quote(text)})", null);
        });
        if (connection is null) return;
        transport = token;
        var origin = Quote(Origin.GetLeftPart(UriPartial.Authority));
        var message = Quote(bridge.PortMessage);
        var script = $$"""
            (() => {
                if (window !== window.top || location.protocol + '//' + location.host !== {{origin}}) return false;
                const token = {{tokenLiteral}};
                const channel = new MessageChannel();
                channel.port1.onmessage = ({ data }) => {
                    if (typeof data === 'string') window.webkit.messageHandlers.sharpite.postMessage(token + ':' + data);
                };
                Object.defineProperty(globalThis, '__sharpiteIosReceive', {
                    value: (candidate, text) => { if (candidate === token) channel.port1.postMessage(text); }
                });
                window.postMessage({{message}}, '*', [channel.port2]);
                return true;
            })();
            """;
        View.EvaluateJavaScript(script, (result, error) =>
        {
            if (transport == token && (error is not null || result is not NSNumber { BoolValue: true }))
            {
                Disconnect();
                onFailure("Sharpite could not connect to this page.");
            }
        });

        static string Quote(string value) => JsonSerializer.Serialize(value, BridgeJson.Default.String);
    }

    private sealed class Navigation(IosWebView owner, Action<string> onFailure) : WKNavigationDelegate
    {
        public override void DecidePolicy(WKWebView webView, WKNavigationAction navigationAction,
            Action<WKNavigationActionPolicy> decisionHandler) =>
            decisionHandler(!owner.closed && navigationAction.TargetFrame?.MainFrame == true &&
                owner.CanNavigate(navigationAction.Request.Url) ? WKNavigationActionPolicy.Allow : WKNavigationActionPolicy.Cancel);

        public override void DidCommitNavigation(WKWebView webView, WKNavigation navigation)
        {
            owner.Disconnect();
            if (!owner.closed) owner.committed = navigation;
        }

        public override void DidFinishNavigation(WKWebView webView, WKNavigation navigation) => owner.Connect(navigation, onFailure);

        public override void DidFailNavigation(WKWebView webView, WKNavigation navigation, NSError error) => Failed(error);

        public override void DidFailProvisionalNavigation(WKWebView webView, WKNavigation navigation, NSError error) => Failed(error);

        public override void ContentProcessDidTerminate(WKWebView webView)
        {
            if (!owner.closed) onFailure("The iOS WebView stopped unexpectedly. Reopen this scene to try again.");
        }

        private void Failed(NSError error)
        {
            if (!owner.closed && !(error.Domain == "NSURLErrorDomain" && error.Code == -999) &&
                !(error.Domain == "WebKitErrorDomain" && error.Code == 102))
                onFailure("Sharpite could not load this page.");
        }
    }
}
