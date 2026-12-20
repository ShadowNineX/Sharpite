using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Sharpite;

/// <summary>Handles an app asset request on a background thread.</summary>
/// <param name="window">Window whose webview made the request.</param>
/// <param name="request">Request URI, method, headers and optional body. Valid until response serialization completes.</param>
/// <param name="cancellationToken">Signals that the request or app has been retired.</param>
/// <returns>The response, which Sharpite reads and disposes.</returns>
public delegate ValueTask<HttpResponseMessage> AssetRequestHandler(
    Window window, HttpRequestMessage request, CancellationToken cancellationToken);

public sealed partial class SharpiteBuilder
{
    private readonly List<Func<AssetRequestHandler, AssetRequestHandler>> assetMiddleware = [];

    /// <summary>Adds middleware around packaged or disk-based app assets. The first registered middleware runs first.</summary>
    /// <param name="middleware">Wraps the next handler. The wrapper can change the request or response, or supply its own response.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseAssetMiddleware(Func<AssetRequestHandler, AssetRequestHandler> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        assetMiddleware.Add(middleware);
        return this;
    }

    internal AssetRequestHandler? BuildAssetHandler()
    {
        if (assetMiddleware.Count == 0) return null;
        AssetRequestHandler handler = AssetMiddleware.DefaultResponse;
        for (int i = assetMiddleware.Count - 1; i >= 0; i--)
            handler = assetMiddleware[i](handler) ?? throw new InvalidOperationException("Asset middleware returned no handler.");
        return handler;
    }
}

internal static class AssetMiddleware
{
    internal const int HeaderLimit = 32 * 1024;
    internal const int BodyLimit = 16 * 1024 * 1024;
    internal const string AssetCsp = "frame-src 'none'; child-src 'none'; object-src 'none'; frame-ancestors 'none'";

    internal static bool IsFrameworkPath(Uri uri)
    {
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        return path.StartsWith("/_sharpite/", StringComparison.Ordinal) ||
            path.StartsWith("/_framework/", StringComparison.Ordinal) ||
            path.StartsWith("/sharpite/", StringComparison.Ordinal);
    }

    internal static HttpRequestMessage ReadRequest(Uri uri, string method, string headers, byte[] body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (body.Length > 0) request.Content = new ByteArrayContent(body);
        foreach (var line in headers.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = line.IndexOf(':');
            if (split <= 0) continue;
            var name = line[..split];
            var value = line[(split + 1)..].Trim(' ', '\t', '\r');
            if (request.Headers.TryAddWithoutValidation(name, value)) continue;
            request.Content ??= new ByteArrayContent(body);
            request.Content.Headers.TryAddWithoutValidation(name, value);
        }
        return request;
    }

    internal static async ValueTask<HttpResponseMessage> DefaultResponse(
        Window window, HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.RequestUri is not { IsAbsoluteUri: true } uri ||
            !window.OwnsAssetOrigin(uri) || IsFrameworkPath(uri))
            return new(HttpStatusCode.NotFound) { Content = new StringContent("Resource not found") };
        if (window.ForwardDevelopmentAsset(request, token) is { } forwarded)
            return await forwarded.ConfigureAwait(false);
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
        {
            var rejected = new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            rejected.Content.Headers.Allow.Add("GET");
            rejected.Content.Headers.Allow.Add("HEAD");
            return rejected;
        }
        var asset = window.ServeAppAsset(uri);
        var reply = new HttpResponseMessage((HttpStatusCode)asset.Status) { Content = new ByteArrayContent(asset.Bytes) };
        reply.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(asset.Mime);
        return reply;
    }

    internal static async ValueTask<HttpResponseMessage> ForwardFrameworkAsset(
        Window window, HttpRequestMessage request, CancellationToken token) =>
        await window.ForwardDevelopmentAsset(request, token)!.ConfigureAwait(false);

    internal static async Task<Asset> ReadResponse(HttpResponseMessage response, bool head, CancellationToken token,
        bool customResource = false, string? origin = null, CancellationToken? stagingLifetime = null)
    {
        Asset? asset = null;
        try
        {
            asset = await PrepareResponse(response, head, token, customResource, origin, stagingLifetime).ConfigureAwait(false);
            return asset;
        }
        finally
        {
            if (asset?.Body is not HttpAssetBody)
            {
                try { response.Dispose(); }
                catch
                {
                    asset?.Body?.Dispose();
                    throw;
                }
            }
        }
    }

    private static async Task<Asset> PrepareResponse(HttpResponseMessage response, bool head, CancellationToken token,
        bool customResource, string? origin, CancellationToken? stagingLifetime)
    {
        var status = (int)response.StatusCode;
        if (status is < 200 or > 599) throw new InvalidDataException("A final asset response needs status 200–599.");
        var content = response.Content;
        bool noBody = status is 204 or 205 or 304;
        var mime = content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        if (!ValidHeaderValue(mime)) throw new InvalidDataException("Invalid asset content type.");
        byte[] bytes = [];
        long? length = noBody ? null : content.Headers.ContentLength;
        bool stream = !head && !noBody && length != 0 &&
            (content is not ByteArrayContent || length is null or > BrowserPacket.MaxAsset);
        if (!head && !noBody && !stream)
        {
            await content.LoadIntoBufferAsync(BrowserPacket.MaxAsset, token).ConfigureAwait(false);
            bytes = await content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            length = bytes.Length;
        }
        var headers = new StringBuilder();
        foreach (var header in response.Headers.Concat(content.Headers))
        {
            if (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("X-Content-Type-Options", StringComparison.OrdinalIgnoreCase) ||
                customResource && header.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var value in header.Value)
            {
                if (!ValidHeaderValue(value)) throw new InvalidDataException("Invalid asset response header.");
                headers.Append(header.Key).Append(": ").Append(value).Append("\r\n");
                if (headers.Length > HeaderLimit) throw new InvalidDataException("Asset response headers are too large.");
            }
        }
        if (length.HasValue)
            headers.Append("Content-Length: ").Append(length.Value.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        headers.Append("X-Content-Type-Options: nosniff\r\n");
        if (customResource)
        {
            headers.Append("Vary: Origin\r\n");
            if (origin is not null)
                headers.Append("Access-Control-Allow-Origin: ").Append(origin).Append("\r\nAccess-Control-Expose-Headers: *\r\n");
        }
        if (mime.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
            headers.Append("Content-Security-Policy: ").Append(AssetCsp).Append("\r\n");
        var serialized = headers.ToString();
        if (Encoding.UTF8.GetByteCount(serialized) > HeaderLimit)
            throw new InvalidDataException("Asset response headers are too large.");
        if (stream && stagingLifetime is { } lifetime)
        {
            var file = await StageResponse(content, length, token, lifetime).ConfigureAwait(false);
            if (!length.HasValue)
                serialized += string.Create(CultureInfo.InvariantCulture, $"Content-Length: {file.Length}\r\n");
            if (Encoding.UTF8.GetByteCount(serialized) > HeaderLimit)
            {
                file.Dispose();
                throw new InvalidDataException("Asset response headers are too large.");
            }
            return new(status, mime, bytes) { Headers = serialized, Body = file };
        }
        return new(status, mime, bytes)
        {
            Headers = serialized,
            Body = stream ? new HttpAssetBody(response, length ?? -1, token) : null
        };
    }

    private static async Task<FileAssetBody> StageResponse(HttpContent content, long? length,
        CancellationToken token, CancellationToken lifetime)
    {
        // WebView2 requires the response to be available when its deferral
        // completes. Use a seekable temporary file instead of a memory buffer.
        var path = Path.Combine(Path.GetTempPath(), "sharpite-response-" + Guid.NewGuid().ToString("N"));
        FileStream? file = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, AssetBody.MaxChunk,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            await content.CopyToAsync(file, token).ConfigureAwait(false);
            await file.FlushAsync(token).ConfigureAwait(false);
            long actual = file.Length;
            if (length.HasValue && length.Value != actual)
                throw new IOException("Asset response did not match its declared length.");
            var body = new FileAssetBody(file, actual, lifetime);
            file = null;
            return body;
        }
        finally
        {
            if (file is not null) await file.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool ValidHeaderValue(string value) =>
        value.All(c => c >= ' ' && c != '\u007f' || c == '\t');
}
