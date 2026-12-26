using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sharpite;

internal sealed record DesktopHttpRequest(string Url, string Method, string[][] Headers, bool HasBody, string Redirect,
    string? Proxy = null, int? TimeoutMs = null, int? ConnectTimeoutMs = null, int? MaxRedirections = null);
internal sealed record DesktopHttpHead(int Status, string StatusText, string Url, string[][] Headers, bool HasBody, bool Redirected);
internal sealed class HttpScopeDeniedException : Exception;

internal sealed record DesktopHttpExchange(HttpRequestMessage Request, HttpResponseMessage Response, DesktopHttpHead Head) : IDisposable
{
    public void Dispose()
    {
        Response.Dispose();
        Request.Dispose();
    }
}

internal static class DesktopHttp
{
    private const int MaxRedirects = 10;
    private const int ChunkSize = 64 * 1024;
    private static readonly HttpClient Client = CreateClient(null, null);

    private static readonly HashSet<string> TransportHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Content-Length", "Expect", "Host", "Keep-Alive", "TE", "Trailer", "Transfer-Encoding", "Upgrade"
    };
    private static readonly HashSet<string> RestrictedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cookie", "Cookie2", "Forwarded", "Origin", "Referer", "Via", "X-HTTP-Method", "X-HTTP-Method-Override",
        "X-Method-Override", "X-Original-URL", "X-Rewrite-URL"
    };

    private static bool IsToken(string value) => value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) ||
        "!#$%&'*+-.^_`|~".Contains(c));

    internal static string Method(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var method = value.ToUpperInvariant();
        if (value.Length > 32 || !IsToken(value) || method is "CONNECT" or "TRACE" or "TRACK")
            throw new ArgumentException("Unsupported HTTP method.");
        return method;
    }

    internal static async IAsyncEnumerable<BindingValue> Send(DesktopHttpRequest request, ReadOnlyMemory<byte> body,
        DesktopHttpRule[] rules, [EnumeratorCancellation] CancellationToken token, IReadOnlyDictionary<string, Uri>? proxies = null)
    {
        if (!request.HasBody && !body.IsEmpty) throw new ArgumentException("Invalid HTTP body.");
        ValidateRequest(request, rules);
        if (request.TimeoutMs is <= 0 or > 120_000 || request.ConnectTimeoutMs is <= 0 or > 30_000)
            throw new ArgumentOutOfRangeException(nameof(request), "Invalid HTTP timeout.");
        if (request.MaxRedirections is < 0 or > MaxRedirects)
            throw new ArgumentOutOfRangeException(nameof(request), "Invalid HTTP redirect limit.");
        Uri? proxy = null;
        if (request.Proxy is not null && (proxies is null || !proxies.TryGetValue(request.Proxy, out proxy)))
            throw new HttpScopeDeniedException();
        using var lifetime = request.TimeoutMs is not null ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        if (lifetime is not null) { lifetime.CancelAfter(request.TimeoutMs!.Value); token = lifetime.Token; }
        using var customClient = proxy is not null || request.ConnectTimeoutMs is not null
            ? CreateClient(proxy, request.ConnectTimeoutMs) : null;
        using var exchange = await OpenAsync(request, request.HasBody ? () => new ReadOnlyMemoryContent(body) : null,
            rules, token, customClient).ConfigureAwait(false);
        yield return new(JsonSerializer.SerializeToElement(exchange.Head, DesktopJson.Default.DesktopHttpHead));
        if (!exchange.Head.HasBody) yield break;

        await using var stream = await exchange.Response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[ChunkSize];
        while (await stream.ReadAsync(buffer, token).ConfigureAwait(false) is var length and > 0)
            yield return new(default, new BinaryResult(buffer.AsMemory(0, length)));
    }

    internal static async Task<DesktopHttpExchange> OpenAsync(DesktopHttpRequest request, Func<HttpContent>? content,
        DesktopHttpRule[] rules, CancellationToken token, HttpClient? client = null)
    {
        var (uri, method) = ValidateRequest(request, rules);
        if (request.HasBody != (content is not null)) throw new ArgumentException("Invalid HTTP body.");
        var headers = request.Headers;
        for (var hop = 0; ; hop++)
        {
            token.ThrowIfCancellationRequested();
            var message = CreateRequest(uri, method, headers, content);
            HttpResponseMessage? response = null;
            var handedOff = false;
            try
            {
                response = await (client ?? Client).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (IsRedirect(status) && response.Headers.Location is { } location && request.Redirect != "manual" &&
                    !(request.Redirect == "follow" && request.MaxRedirections == 0))
                {
                    if (request.Redirect == "error" || hop >= (request.MaxRedirections ?? MaxRedirects))
                        throw new HttpRequestException("HTTP redirect limit or policy reached.");
                    var next = DesktopHttpRule.ParseDestination(new Uri(uri, location).GetLeftPart(UriPartial.Query));
                    if ((status is 301 or 302 && method == "POST") || (status == 303 && method != "HEAD"))
                    {
                        method = "GET";
                        content = null;
                    }
                    if (uri.Scheme == "https" && next.Scheme == "http") throw new HttpScopeDeniedException();
                    CheckScope(next, method, rules);
                    if (!string.Equals(uri.GetLeftPart(UriPartial.Authority), next.GetLeftPart(UriPartial.Authority),
                        StringComparison.OrdinalIgnoreCase))
                    {
                        if (content is not null) throw new HttpScopeDeniedException();
                        // Treat all caller-provided headers as potentially sensitive.
                        headers = [];
                    }
                    uri = next;
                    continue;
                }

                if (status is < 200 or > 599) throw new HttpRequestException("Unsupported HTTP response status.");
                var hasResponseBody = method != "HEAD" && status is not (204 or 205 or 304);
                var head = new DesktopHttpHead(status, response.ReasonPhrase ?? "", uri.AbsoluteUri, ReadHeaders(response),
                    hasResponseBody, hop != 0);
                var exchange = new DesktopHttpExchange(message, response, head);
                handedOff = true;
                return exchange;
            }
            finally
            {
                if (!handedOff)
                {
                    response?.Dispose();
                    message.Dispose();
                }
            }
        }
    }

    private static HttpClient CreateClient(Uri? proxy, int? connectTimeoutMs)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            ConnectTimeout = TimeSpan.FromMilliseconds(connectTimeoutMs ?? 10_000),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        if (proxy is not null) handler.Proxy = new WebProxy(proxy);
        return new(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static (Uri Uri, string Method) ValidateRequest(DesktopHttpRequest request, DesktopHttpRule[] rules)
    {
        ArgumentException.ThrowIfNullOrEmpty(request.Url);
        var uri = DesktopHttpRule.ParseDestination(request.Url);
        var method = Method(request.Method);
        if (request.HasBody && method is ("GET" or "HEAD") || request.Redirect is not ("follow" or "error" or "manual"))
            throw new ArgumentException("Invalid HTTP body or redirect mode.");
        CheckScope(uri, method, rules);
        ValidateHeaders(request.Headers);
        return (uri, method);
    }

    private static bool IsRedirect(int status) => status is 301 or 302 or 303 or 307 or 308;

    internal static void CheckScope(Uri uri, string method, DesktopHttpRule[] rules)
    {
        var path = DesktopHttpRule.NormalPath(uri);
        if (rules.Any(rule => !rule.Allowed && rule.Matches(uri, path, method)) ||
            !rules.Any(rule => rule.Allowed && rule.Matches(uri, path, method))) throw new HttpScopeDeniedException();
    }

    internal static void ValidateHeaders(string[][]? headers)
    {
        if (headers is null || headers.Length > 64) throw new ArgumentException("Invalid number of HTTP headers.");
        var length = 0;
        foreach (var header in headers)
        {
            if (header is not [string name, string value] || name.Length > 128 || !IsToken(name) || value.Length > 8192 ||
                value.Any(c => c > 0xff || char.IsControl(c) && c != '\t') ||
                (length += name.Length + value.Length) > 32768)
                throw new ArgumentException("Invalid HTTP request header.");
            if (TransportHeaders.Contains(name) || RestrictedRequestHeaders.Contains(name) ||
                name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase))
                throw new HttpScopeDeniedException();
        }
    }

    private static HttpRequestMessage CreateRequest(Uri uri, string method, string[][] headers, Func<HttpContent>? createContent)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), uri);
        try
        {
            request.Content = createContent?.Invoke();
            foreach (var header in headers)
            {
                var name = header[0];
                if (request.Headers.TryAddWithoutValidation(name, header[1])) continue;
                if (request.Content is { } content) content.Headers.TryAddWithoutValidation(name, header[1]);
            }
            return request;
        }
        catch { request.Dispose(); throw; }
    }

    private static string[][] ReadHeaders(HttpResponseMessage response)
    {
        static IEnumerable<string[]> GetHeaders(HttpHeaders headers) => headers.NonValidated
            .Where(header => !TransportHeaders.Contains(header.Key) || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            .Where(header => !header.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) &&
                !header.Key.Equals("Set-Cookie2", StringComparison.OrdinalIgnoreCase))
            .SelectMany(header => header.Value.Select(value => new[] { header.Key, value }));
        return GetHeaders(response.Headers).Concat(GetHeaders(response.Content.Headers)).ToArray();
    }
}
