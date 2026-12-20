namespace Sharpite;

/// <summary>Includes an event declared in a referenced assembly in the application's generated bindings.</summary>
/// <typeparam name="TEvent">The public event contract to include.</typeparam>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class JsEventAttribute<TEvent> : Attribute where TEvent : IEvent;

/// <summary>A URL accepted by the mobile activity's deep-link policy.</summary>
/// <param name="Url">The absolute URL received from the platform.</param>
/// <param name="Sequence">An increasing number within the activity and its saved state.</param>
public sealed record MobileDeepLinkOpened(string Url, int Sequence) : IEvent;

/// <summary>Provides the latest accepted URL for the mobile activity.</summary>
[JsName("deepLinks")]
public interface IMobileDeepLinks
{
    /// <summary>Occurs on the platform UI thread when the activity receives a new allowed link.</summary>
    event Action<MobileDeepLinkOpened>? Opened;

    /// <summary>Gets the latest allowed launch or activation URL, if there has been one.</summary>
    MobileDeepLinkOpened? GetCurrent();
}

/// <summary>Specifies the custom schemes and web URLs the mobile activity may deliver to the app.</summary>
public sealed class MobileDeepLinkOptions
{
    internal readonly HashSet<string> Schemes = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<WebLink> WebLinks = [];

    /// <summary>Allows a custom URI scheme registered for the app.</summary>
    /// <param name="scheme">The scheme without its colon.</param>
    public MobileDeepLinkOptions AllowScheme(string scheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        if (!Uri.CheckSchemeName(scheme) || scheme.ToLowerInvariant() is
            "http" or "https" or "file" or "content" or "javascript" or "data" or "intent" or "about")
            throw new ArgumentException("Supply a custom URI scheme.", nameof(scheme));
        Schemes.Add(scheme);
        return this;
    }

    /// <summary>Allows a web link at an exact origin and path.</summary>
    /// <param name="url">The HTTP or HTTPS URL with a DNS host and without a query or fragment.</param>
    /// <param name="includeDescendants">Whether to also accept paths below the specified path.</param>
    public MobileDeepLinkOptions AllowWebLink(string url, bool includeDescendants = false)
    {
        if (!MobileDeepLinks.TryParse(url, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.HostNameType != UriHostNameType.Dns || url.Contains('?') || url.Contains('#') ||
            MobileDeepLinks.HasEscapedSeparator(uri.AbsolutePath))
            throw new ArgumentException("Supply an HTTP or HTTPS URL with a DNS host and a literal path boundary.", nameof(url));
        var path = uri.AbsolutePath;
        var prefix = includeDescendants ? (path.EndsWith('/') ? path : path + "/") : null;
        WebLinks.Add(new(WebOrigin.Key(uri), path, prefix));
        return this;
    }

    internal sealed record WebLink(string Origin, string Path, string? Prefix);
}

internal sealed class MobileDeepLinks(MobileDeepLinkOptions options) : IMobileDeepLinks
{
    private readonly HashSet<string> schemes = new(options.Schemes, StringComparer.OrdinalIgnoreCase);
    private readonly MobileDeepLinkOptions.WebLink[] webLinks = options.WebLinks.ToArray();
    private MobileDeepLinkOpened? current;

    public event Action<MobileDeepLinkOpened>? Opened;

    public MobileDeepLinkOpened? GetCurrent() => Volatile.Read(ref current);

    internal string? Match(string? url)
    {
        if (!TryParse(url, out var uri)) return null;
        if (schemes.Contains(uri.Scheme)) return uri.AbsoluteUri;
        if (uri.Scheme is not ("http" or "https") || uri.HostNameType != UriHostNameType.Dns ||
            HasEscapedSeparator(uri.AbsolutePath)) return null;
        var origin = WebOrigin.Key(uri);
        return webLinks.Any(link => StringComparer.OrdinalIgnoreCase.Equals(origin, link.Origin) &&
            (uri.AbsolutePath == link.Path || link.Prefix is { } prefix && uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)))
            ? uri.AbsoluteUri : null;
    }

    // Platform entry points call these methods on the activity's UI thread.
    internal void Restore(string? url, int sequence)
    {
        if (sequence > 0 && Match(url) is { } accepted) Volatile.Write(ref current, new(accepted, sequence));
    }

    internal MobileDeepLinkOpened? Accept(string? url)
    {
        if (Match(url) is not { } accepted) return null;
        var value = new MobileDeepLinkOpened(accepted, checked((current?.Sequence ?? 0) + 1));
        Volatile.Write(ref current, value);
        return value;
    }

    internal void Notify(MobileDeepLinkOpened link)
    {
        if (Opened is not { } opened) return;
        foreach (Action<MobileDeepLinkOpened> handler in opened.GetInvocationList())
        {
            try { handler(link); }
            catch (Exception error) { Console.Error.WriteLine($"Sharpite mobile deep-link handler failed ({error.GetType().Name})."); }
        }
    }

    internal static bool TryParse(string? value, out Uri uri)
    {
        if (value is { Length: > 0 and <= 65536 } && !value.Contains('\\') &&
            !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl) &&
            Uri.TryCreate(value, UriKind.Absolute, out var candidate) && candidate.IsWellFormedOriginalString() &&
            candidate.UserInfo.Length == 0)
        {
            uri = candidate;
            return true;
        }
        uri = null!;
        return false;
    }

    internal static bool HasEscapedSeparator(string path) => path.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("%5c", StringComparison.OrdinalIgnoreCase);
}
