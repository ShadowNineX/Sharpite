using System.Text;

namespace Sharpite;

// The platform calls the document methods on its UI thread. Asset requests may
// run on a WebView worker while the activity is closing.
internal sealed class EmbeddedWebView(AssetStore assets, IServiceProvider services, IReadOnlySet<Type> exports,
    Action<Action> post, Uri? appOrigin = null) : IAsyncDisposable
{
    internal static readonly Uri Origin = new("https://sharpite.localhost/");
    internal const string BridgePath = "/_sharpite/bridge.js";
    internal const string ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "base-uri 'none'; form-action 'self'; " + AssetMiddleware.AssetCsp;

    private readonly string secret = BridgeScript.CreateSecret();
    private readonly List<Task> retiring = [];
    private byte[]? bridge;
    private bool closed;
    private Connection? current;
    internal Document? Document { get; private set; }
    internal Uri AppOrigin { get; } = appOrigin ?? Origin;
    internal string PortMessage => $"sharpite:port:{secret}";

    private static bool Owns(Uri uri, Uri origin) => uri.IsAbsoluteUri && uri.UserInfo.Length == 0 && WebOrigin.Matches(uri, origin);

    internal bool CanNavigate(Uri uri) => Owns(uri, AppOrigin) && !AssetMiddleware.IsFrameworkPath(uri);

    internal Asset Serve(Uri uri)
    {
        if (!Owns(uri, AppOrigin)) return Asset.Missing;
        lock (assets)
        {
            if (closed) return Asset.Missing;
            if (uri.AbsolutePath == BridgePath && uri.Query.Length == 0)
                return new(200, "text/javascript", bridge ??= Encoding.UTF8.GetBytes(
                    BridgeScript.Build([AppOrigin.GetLeftPart(UriPartial.Authority)], secret, messagePort: true)));
            if (AssetMiddleware.IsFrameworkPath(uri) && uri.AbsolutePath != "/sharpite/bindings.js")
                return Asset.Missing;
            return assets.Serve(uri);
        }
    }

    internal Connection? Connect(Uri uri, Action<string> send)
    {
        if (closed || current is not null || !CanNavigate(uri)) return null;
        return current = new(this, send);
    }

    internal void Disconnect()
    {
        current = null;
        if (Document is not { } previous) return;
        Document = null;
        retiring.RemoveAll(task => task.IsCompletedSuccessfully);
        retiring.Add(previous.EndAsync());
    }

    private void Receive(Connection source, string text, Action<string> send)
    {
        if (current != source ||
            BridgeScript.ReadMessage(text, secret) is not { DocumentId: { } id } message) return;
        if (Document is not { } document)
        {
            if (message.Kind == "hello")
                Document = new(services, exports, null, id, post,
                    value => { if (current == source) send(value); });
        }
        else if (document.Id == id) document.Receive(message);
    }

    internal sealed class Connection(EmbeddedWebView owner, Action<string> send)
    {
        internal void Receive(string text) => owner.Receive(this, text, send);
    }

    public async ValueTask DisposeAsync()
    {
        lock (assets)
        {
            if (closed) return;
            closed = true;
            assets.Dispose();
        }
        Disconnect();
        await Task.WhenAll(retiring).ConfigureAwait(false);
    }
}
