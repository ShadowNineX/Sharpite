namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal Dictionary<string, AssetRequestHandler> ResourceSchemes { get; } = new(StringComparer.Ordinal);

    /// <summary>Registers a named webview resource origin and its asynchronous handler.</summary>
    /// <param name="name">Name containing lowercase ASCII letters, digits and hyphens, beginning with a letter.</param>
    /// <param name="handler">Handler for resources on the origin, including requests made during development.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder RegisterResourceScheme(string name, AssetRequestHandler handler)
    {
        ResourceScheme.ValidateName(name);
        ArgumentNullException.ThrowIfNull(handler);
        if (!ResourceSchemes.TryAdd(name, handler))
            throw new ArgumentException($"Resource scheme '{name}' is already registered.", nameof(name));
        return this;
    }
}

public sealed partial class SharpiteApp
{
    private readonly Dictionary<string, AssetRequestHandler> resourceSchemes;
    internal IEnumerable<string> ResourceSchemeNames => resourceSchemes.Keys;

    /// <summary>Gets the browser URL for a registered resource origin on the selected backend.</summary>
    /// <param name="name">The name passed to <see cref="SharpiteBuilder.RegisterResourceScheme"/>.</param>
    /// <returns>An absolute origin URI with a trailing slash. Resolve resource paths against this URI.</returns>
    public Uri GetResourceOrigin(string name)
    {
        ResourceScheme.ValidateName(name);
        if (!resourceSchemes.ContainsKey(name))
            throw new ArgumentException($"Resource scheme '{name}' is not registered.", nameof(name));
        return ResourceScheme.Origin(name, UsesHttpsResources);
    }

    private bool UsesHttpsResources => OperatingSystem.IsWindows() || Backend == WebViewBackend.Chromium;

    private AssetRequestHandler? FindResourceHandler(Uri uri) =>
        ResourceScheme.Name(uri, UsesHttpsResources) is { } name ? resourceSchemes.GetValueOrDefault(name) : null;
}

internal static class ResourceScheme
{
    internal const string SchemePrefix = "sharpite-res-";
    private const string HostSuffix = ".sharpite-resource.localhost";

    internal static void ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!ValidName(name))
            throw new ArgumentException("Use up to 63 lowercase ASCII letters, digits and hyphens, starting with a letter and ending with a letter or digit.", nameof(name));
    }

    private static bool ValidName(string name) =>
        name.Length is > 0 and <= 63 && name[0] is >= 'a' and <= 'z' && name[^1] != '-' &&
        name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    internal static Uri Origin(string name, bool https) =>
        new(https ? $"https://{name}{HostSuffix}/" : $"{SchemePrefix}{name}://localhost/");

    internal static bool IsResourceHost(string host) => host.EndsWith(HostSuffix, StringComparison.OrdinalIgnoreCase);

    internal static string? Name(Uri uri, bool https)
    {
        if (!uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        if (https && uri.Scheme == "https" && IsResourceHost(uri.IdnHost))
            return uri.IdnHost[..^HostSuffix.Length];
        if (!https && uri.Host == "localhost" && uri.Scheme.StartsWith(SchemePrefix, StringComparison.Ordinal))
            return uri.Scheme[SchemePrefix.Length..];
        return null;
    }

    internal static bool MatchesPageOrigin(Uri page, string origin) =>
        origin == page.GetLeftPart(UriPartial.Authority) ||
        origin == "null" && (page.Scheme == "sharpite" || page.Scheme.StartsWith(SchemePrefix, StringComparison.Ordinal));

    internal static bool IsHttpToken(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^`_|~".Contains(c));

    internal static async Task<Asset> HandleRequest(Window window, HttpRequestMessage request,
        AssetRequestHandler handler, CancellationToken token, CancellationToken? stagingLifetime = null)
    {
        string? origin = null;
        if (request.Headers.TryGetValues("Origin", out var origins))
        {
            var values = origins.ToArray();
            if (values.Length != 1 || !MatchesPageOrigin(window.BaseUri, values[0]))
                return Empty(403);
            origin = values[0];
        }
        if (request.Method == HttpMethod.Options && origin is not null &&
            request.Headers.TryGetValues("Access-Control-Request-Method", out var requestedMethod))
        {
            var methods = requestedMethod.ToArray();
            var names = request.Headers.TryGetValues("Access-Control-Request-Headers", out var requestedHeaders)
                ? string.Join(',', requestedHeaders).Split(',').Select(value => value.Trim()).ToArray() : [];
            if (methods.Length != 1 || !IsHttpToken(methods[0]) || names.Any(value => !IsHttpToken(value)))
                return Empty(400);
            var headers = $"Access-Control-Allow-Origin: {origin}\r\nAccess-Control-Allow-Methods: {methods[0]}\r\n" +
                "Vary: Origin, Access-Control-Request-Method, Access-Control-Request-Headers\r\n";
            if (names.Length != 0) headers += $"Access-Control-Allow-Headers: {string.Join(", ", names)}\r\n";
            return Empty(204) with { Headers = headers };
        }
        bool head = request.Method == HttpMethod.Head;
        var response = await handler(window, request, token).ConfigureAwait(false);
        return await AssetMiddleware.ReadResponse(response, head, token,
            customResource: true, origin: origin, stagingLifetime: stagingLifetime).ConfigureAwait(false);
    }

    private static Asset Empty(int status) =>
        new(status, "text/plain", []) { Headers = "Content-Length: 0\r\n" };
}
