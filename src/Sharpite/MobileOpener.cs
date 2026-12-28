using System.Text.Json.Serialization;

namespace Sharpite;

/// <summary>Controls how the mobile system presents an authorized URL.</summary>
public enum MobileUrlPresentation
{
    /// <summary>Uses the device's default application for the URL.</summary>
    [JsonStringEnumMemberName("external")] External,
    /// <summary>Uses the platform's in-app browser, where available.</summary>
    [JsonStringEnumMemberName("inAppBrowser")] InAppBrowser
}

/// <summary>The destination or presentation is outside the app's opener grants.</summary>
public sealed class MobileOpenerDeniedException() : JsException("mobile_opener_denied", "This URL handoff is not enabled.");

/// <summary>The foreground host or a system handler for the requested presentation is unavailable.</summary>
public sealed class MobileOpenerUnavailableException() : JsException("mobile_opener_unavailable", "The system could not open this URL.");

/// <summary>Opens a scoped URL from a foreground Android activity or iOS scene.</summary>
public interface IMobileOpener
{
    /// <summary>Hands an allowed URL to the operating system.</summary>
    /// <param name="url">The absolute URL to open.</param>
    /// <param name="presentation">Use the default app or a platform in-app browser.</param>
    /// <param name="cancellationToken">Cancels the pending handoff. A completed handoff belongs to the operating system.</param>
    [JsThrows<MobileOpenerDeniedException>, JsThrows<MobileOpenerUnavailableException>]
    Task OpenUrlAsync(string url, MobileUrlPresentation presentation = MobileUrlPresentation.External,
        CancellationToken cancellationToken = default);
}

/// <summary>Configures which URL handoffs a local page may request.</summary>
public sealed class MobileOpenerOptions
{
    internal readonly List<MobileOpenerWebRule> WebRules = [];
    internal readonly HashSet<string> Schemes = new(StringComparer.OrdinalIgnoreCase);
    internal readonly HashSet<string> ExactUris = new(StringComparer.Ordinal);

    /// <summary>Grants a web origin and path for one presentation.</summary>
    /// <param name="url">An HTTP or HTTPS URL with no query or fragment.</param>
    /// <param name="includeDescendants">Whether to also match paths below the configured path.</param>
    /// <param name="presentation">The presentation that this rule grants.</param>
    public MobileOpenerOptions AllowWebLink(string url, bool includeDescendants = false,
        MobileUrlPresentation presentation = MobileUrlPresentation.External) =>
        SetWebRule(url, includeDescendants, presentation, allowed: true);

    /// <summary>Excludes a web origin and path from the grants for one presentation.</summary>
    /// <param name="url">An HTTP or HTTPS URL with no query or fragment.</param>
    /// <param name="includeDescendants">Whether to also match paths below the configured path.</param>
    /// <param name="presentation">The presentation that this rule excludes.</param>
    public MobileOpenerOptions DenyWebLink(string url, bool includeDescendants = false,
        MobileUrlPresentation presentation = MobileUrlPresentation.External) =>
        SetWebRule(url, includeDescendants, presentation, allowed: false);

    /// <summary>Grants external handoff for a non-web scheme such as <c>mailto</c> or a registered app scheme.</summary>
    /// <param name="scheme">The scheme name without a trailing colon.</param>
    public MobileOpenerOptions AllowScheme(string scheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        if (!Uri.CheckSchemeName(scheme) || !MobileOpener.IsExternalScheme(scheme.ToLowerInvariant()))
            throw new ArgumentException("Supply a permitted non-web URI scheme.", nameof(scheme));
        Schemes.Add(scheme);
        return this;
    }

    /// <summary>Grants external handoff for one exact non-web URI, including any query or fragment.</summary>
    /// <param name="uri">The absolute URI the system may open.</param>
    public MobileOpenerOptions AllowUri(string uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!MobileOpener.TryParse(uri, out var address) || !MobileOpener.IsExternalScheme(address.Scheme))
            throw new ArgumentException("Supply an absolute non-web URI for external handoff.", nameof(uri));
        ExactUris.Add(address.AbsoluteUri);
        return this;
    }

    private MobileOpenerOptions SetWebRule(string url, bool descendants, MobileUrlPresentation presentation, bool allowed)
    {
        ArgumentNullException.ThrowIfNull(url);
        MobileOpener.CheckPresentation(presentation);
        if (!MobileOpener.TryParse(url, out var address) || !MobileOpener.IsWeb(address) ||
            url.Contains('?') || url.Contains('#') || !MobileOpener.TryGetWebPath(address, out var path))
            throw new ArgumentException("Supply an HTTP or HTTPS URL with an unambiguous path, without a query or fragment.", nameof(url));
        var prefix = descendants ? (path.EndsWith('/') ? path : path + "/") : null;
        WebRules.Add(new(WebOrigin.Key(address), path, prefix, presentation, allowed));
        return this;
    }
}

internal sealed record MobileOpenerWebRule(string Origin, string Path, string? Prefix, MobileUrlPresentation Presentation, bool Allowed)
{
    internal bool Matches(string origin, string path, MobileUrlPresentation presentation) =>
        Presentation == presentation && string.Equals(Origin, origin, StringComparison.OrdinalIgnoreCase) &&
        (Path == path || Prefix is { } prefix && path.StartsWith(prefix, StringComparison.Ordinal));
}

internal abstract class MobileOpener(MobileOpenerOptions options) : IMobileOpener
{
    private readonly MobileOpenerWebRule[] webRules = options.WebRules.ToArray();
    private readonly HashSet<string> schemes = new(options.Schemes, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> exactUris = new(options.ExactUris, StringComparer.Ordinal);

    public Task OpenUrlAsync(string url, MobileUrlPresentation presentation, CancellationToken cancellationToken)
    {
        CheckPresentation(presentation);
        if (!TryParse(url, out var address) || !Allowed(address, presentation)) throw new MobileOpenerDeniedException();
        cancellationToken.ThrowIfCancellationRequested();
        return OpenCoreAsync(address, presentation, cancellationToken);
    }

    protected abstract Task OpenCoreAsync(Uri uri, MobileUrlPresentation presentation, CancellationToken cancellationToken);

    private bool Allowed(Uri uri, MobileUrlPresentation presentation)
    {
        if (!IsWeb(uri)) return presentation == MobileUrlPresentation.External && IsExternalScheme(uri.Scheme) &&
            (schemes.Contains(uri.Scheme) || exactUris.Contains(uri.AbsoluteUri));
        if (!TryGetWebPath(uri, out var path)) return false;
        var origin = WebOrigin.Key(uri);
        var allowed = false;
        foreach (var rule in webRules)
        {
            if (!rule.Matches(origin, path, presentation)) continue;
            if (!rule.Allowed) return false;
            allowed = true;
        }
        return allowed;
    }

    internal static void CheckPresentation(MobileUrlPresentation presentation)
    {
        if (presentation is not (MobileUrlPresentation.External or MobileUrlPresentation.InAppBrowser))
            throw new ArgumentOutOfRangeException(nameof(presentation));
    }

    internal static bool IsWeb(Uri uri) => uri.Scheme is "http" or "https";

    internal static bool IsExternalScheme(string scheme) => scheme is not ("http" or "https" or "file" or "content" or
        "intent" or "android-app" or "javascript" or "data" or "about" or "blob" or "filesystem" or "view-source" or
        "chrome" or "chrome-extension" or "sharpite");

    internal static bool TryParse(string? value, out Uri address)
    {
        if (value is { Length: > 0 and <= 8192 } && !value.Contains('\\') &&
            !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl) &&
            Uri.TryCreate(value, UriKind.Absolute, out var candidate) && candidate.IsWellFormedOriginalString())
        {
            // System.Uri treats the recipient of an opaque mailto URI as a user-info component.
            if (candidate.UserInfo.Length == 0 || candidate.Scheme == "mailto" &&
                !value.AsSpan("mailto:".Length).StartsWith("//", StringComparison.Ordinal) && !candidate.UserInfo.Contains(':'))
            {
                address = candidate;
                return true;
            }
        }
        address = null!;
        return false;
    }

    internal static bool TryGetWebPath(Uri address, out string path)
    {
        path = "";
        if (address.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || address.IdnHost.Contains('%')) return false;
        try { path = DesktopHttpRule.NormalPath(address); }
        catch (ArgumentException) { return false; }
        return true;
    }
}
