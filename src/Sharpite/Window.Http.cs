using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal readonly List<DesktopHttpRule> HttpRules = [];
    internal readonly Dictionary<string, Uri> HttpProxies = new(StringComparer.Ordinal);

    /// <summary>Allows the page to select a named, application-configured HTTP proxy for fetch requests.</summary>
    /// <param name="name">A lowercase identifier used in the page's request options.</param>
    /// <param name="url">An HTTP or HTTPS proxy origin without credentials, path, query or fragment.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowHttpProxy(string name, string url)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(url);
        if (name.Length is < 1 or > 32 || name[0] is < 'a' or > 'z' ||
            name.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')))
            throw new ArgumentException("Use a lowercase proxy name of at most 32 letters, digits, hyphens or underscores.", nameof(name));
        var uri = DesktopHttpRule.ParseDestination(url);
        if (uri.AbsolutePath != "/" || uri.Query.Length != 0 || url.Contains('?'))
            throw new ArgumentException("Use an HTTP proxy origin without a path or query.", nameof(url));
        if (HttpProxies.Count >= 16 || !HttpProxies.TryAdd(name, uri))
            throw new ArgumentException("Proxy names must be unique and each window may configure at most 16.", nameof(name));
        return this;
    }

    /// <summary>Allows a local page to make host-backed HTTP requests to a destination.</summary>
    /// <param name="url">An HTTP or HTTPS origin, exact path, or path ending in a slash to include descendants.
    /// Put <c>*.</c> before a DNS host to match its subdomains.</param>
    /// <param name="methods">Optional HTTP methods to match. An empty list matches any supported method.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowHttp(string url, params string[] methods)
    {
        HttpRules.Add(DesktopHttpRule.Parse(url, methods, allowed: true));
        return this;
    }

    /// <summary>Excludes an HTTP destination or method from a local page's HTTP grants.</summary>
    /// <param name="url">A destination in the same format as <see cref="AllowHttp"/>.</param>
    /// <param name="methods">Optional HTTP methods to match. An empty list excludes all methods at this destination.</param>
    /// <returns>These options.</returns>
    public WindowOptions DenyHttp(string url, params string[] methods)
    {
        HttpRules.Add(DesktopHttpRule.Parse(url, methods, allowed: false));
        return this;
    }
}

internal sealed record DesktopHttpRule(bool Allowed, string Scheme, string Host, int Port, bool Subdomains,
    string Path, bool Descendants, HashSet<string> Methods)
{
    internal static DesktopHttpRule Parse(string url, string[] methods, bool allowed, bool webSocket = false)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(methods);
        var hostStart = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var wildcard = hostStart > 2 && url.AsSpan(hostStart).StartsWith("*.", StringComparison.Ordinal);
        var uri = ParseDestination(wildcard ? url.Remove(hostStart, 2) : url, webSocket);
        if (uri.Query.Length != 0 || url.Contains('?') || wildcard && uri.HostNameType != UriHostNameType.Dns)
            throw new ArgumentException("Supply a destination scope without a query and use wildcards only for DNS hosts.", nameof(url));
        var path = NormalPath(uri);
        var descendants = path.EndsWith('/');
        var verbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var method in methods) verbs.Add(DesktopHttp.Method(method));
        return new(allowed, uri.Scheme, uri.IdnHost, uri.Port, wildcard, path, descendants, verbs);
    }

    internal bool Matches(Uri uri, string path, string method)
    {
        if (uri.Scheme != Scheme || uri.Port != Port || Methods.Count > 0 && !Methods.Contains(method)) return false;
        var hostMatches = Subdomains ? uri.IdnHost.EndsWith("." + Host, StringComparison.OrdinalIgnoreCase)
            : string.Equals(uri.IdnHost, Host, StringComparison.OrdinalIgnoreCase);
        if (!hostMatches) return false;
        var comparison = Allowed ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return Descendants
            ? path.StartsWith(Path, comparison) || path.AsSpan().Equals(Path.AsSpan(0, Path.Length - 1), comparison)
            : path.Equals(Path, comparison);
    }

    internal static Uri ParseDestination(string url, bool webSocket = false)
    {
        if (url.Length > 8192 || url.Any(c => char.IsControl(c) || c == '\\') || url != url.Trim() ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (webSocket ? uri.Scheme is not ("ws" or "wss") : uri.Scheme is not ("http" or "https")) ||
            uri.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || uri.IdnHost.Contains('%') ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException(webSocket ? "Supply an absolute WS or WSS URL without credentials or a fragment."
                : "Supply an absolute HTTP or HTTPS URL without credentials or a fragment.");
        return uri;
    }

    internal static string NormalPath(Uri uri)
    {
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        // Check the path the server will receive and refuse ambiguous escaping of separators.
        if (uri.AbsolutePath.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            path.AsSpan().ContainsAny('%', '\\', ';') || path.Contains("//", StringComparison.Ordinal) || path.Any(char.IsControl) ||
            path.Split('/').Any(segment => segment is "." or ".."))
            throw new ArgumentException("Use an unambiguous HTTP path.");
        return path;
    }
}

public sealed partial class Window
{
    private bool PermitsHttp => IsLocalDesktopPage && Options.HttpRules.Any(rule => rule.Allowed);

    private Export ResolveHttp(DesktopMethod method, Document sender) => new(null, true,
        (_, args, _) =>
        {
            method.SuppliedCount(args.GetArrayLength(), null);
            throw new InvalidOperationException("HTTP requests use the streaming bridge.");
        })
    {
        BinaryIndex = 1,
        InvokeStream = (_, args, omitted, body, token) => InvokeHttp(method, sender, args, omitted, body, token)
    };

    private async IAsyncEnumerable<BindingValue> InvokeHttp(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, BinaryInput body, [EnumeratorCancellation] CancellationToken token)
    {
        method.SuppliedCount(args.GetArrayLength(), omitted);
        var request = args[0].Deserialize(DesktopJson.Default.DesktopHttpRequest)
            ?? throw new ArgumentException("Expected HTTP request options.");
        var policy = await app.OnUiAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (document != sender || !PermitsHttp) throw new OperationCanceledException();
            return (Rules: Options.HttpRules.ToArray(), Proxies: new Dictionary<string, Uri>(Options.HttpProxies, StringComparer.Ordinal));
        }).ConfigureAwait(false);
        await foreach (var item in DesktopHttp.Send(request, body.Bytes, policy.Rules, token, policy.Proxies).ConfigureAwait(false)) yield return item;
    }
}
