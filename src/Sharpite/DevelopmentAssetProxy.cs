using System.Net.Http.Headers;

namespace Sharpite;

// Vite is a single loopback origin supplied by the development launcher.
// The webview continues to request app-local URLs, including its initial HTML.
internal sealed class DevelopmentAssetProxy(Uri upstream) : IDisposable
{
    private readonly HttpClient client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false
    });

    internal async Task<HttpResponseMessage> ForwardAsync(HttpRequestMessage request, Uri appOrigin, CancellationToken token)
    {
        var target = Retarget(upstream, request.RequestUri!);
        using var outgoing = new HttpRequestMessage(request.Method, target);
        var connection = ConnectionHeaders(request.Headers.Connection);
        foreach (var header in request.Headers)
        {
            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                connection.Contains(header.Key)) continue;
            outgoing.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        // The middleware request owns its content. SendAsync finishes sending
        // it before returning the upstream response headers.
        outgoing.Content = request.Content;
        try
        {
            var response = await client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            try
            {
                response.RequestMessage = request;
                var responseConnection = ConnectionHeaders(response.Headers.Connection);
                RemoveConnectionHeaders(response.Headers, responseConnection);
                RemoveConnectionHeaders(response.Content.Headers, responseConnection);
                if (response.Headers.Location is { } location &&
                    (location.IsAbsoluteUri || location.OriginalString.StartsWith("//", StringComparison.Ordinal)) &&
                    Uri.TryCreate(target, location, out var redirect) && WebOrigin.Matches(redirect, upstream))
                    response.Headers.Location = Retarget(appOrigin, redirect, includeFragment: true);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
        finally
        {
            outgoing.Content = null;
        }
    }

    private static Uri Retarget(Uri origin, Uri route, bool includeFragment = false) =>
        new(origin.GetLeftPart(UriPartial.Authority) + route.PathAndQuery + (includeFragment ? route.Fragment : ""));

    private static void RemoveConnectionHeaders(HttpHeaders headers, HashSet<string> connection)
    {
        foreach (var name in headers.NonValidated.Select(header => header.Key).Where(connection.Contains).ToArray())
            headers.Remove(name);
    }

    private static HashSet<string> ConnectionHeaders(IEnumerable<string> named) => new(named, StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade"
    };

    public void Dispose() => client.Dispose();
}
