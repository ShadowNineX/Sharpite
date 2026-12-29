using System.Text;

namespace Sharpite;

/// <summary>Optional presentation details for a trusted desktop About menu item.</summary>
public sealed record AboutMetadata
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>The application name. When omitted, the platform's default name is used.</summary>
    public string? Name { get; init; }

    /// <summary>The application version. When omitted, the platform's default version is used.</summary>
    public string? Version { get; init; }

    /// <summary>The short version. On Windows and GTK it follows the full version in parentheses.</summary>
    public string? ShortVersion { get; init; }

    /// <summary>The authors shown on Windows and GTK.</summary>
    public IReadOnlyList<string>? Authors { get; init; }

    /// <summary>Plain-text application comments shown on Windows and GTK.</summary>
    public string? Comments { get; init; }

    /// <summary>Copyright information shown on Windows, macOS and GTK.</summary>
    public string? Copyright { get; init; }

    /// <summary>License information shown on Windows and GTK.</summary>
    public string? License { get; init; }

    /// <summary>An absolute HTTP or HTTPS website address. Windows displays plain text and GTK opens the link on explicit activation.</summary>
    public Uri? Website { get; init; }

    /// <summary>Optional text accompanying the website on Windows and GTK.</summary>
    public string? WebsiteLabel { get; init; }

    /// <summary>Plain-text credits shown in the macOS and GTK About dialogs.</summary>
    public string? Credits { get; init; }

    /// <summary>A custom macOS or GTK About icon, up to 1024 pixels per side.</summary>
    public DesktopImage? Icon { get; init; }

    internal AboutMetadata Snapshot()
    {
        Validate(Name, nameof(Name), 128);
        Validate(Version, nameof(Version), 128);
        Validate(ShortVersion, nameof(ShortVersion), 128);
        Validate(Comments, nameof(Comments), 1024, true);
        Validate(Copyright, nameof(Copyright), 256);
        Validate(License, nameof(License), 256);
        Validate(WebsiteLabel, nameof(WebsiteLabel), 128);
        Validate(Credits, nameof(Credits), 2048, true);
        if (Website is { } website && (!website.IsAbsoluteUri || website.Scheme is not ("http" or "https")
            || website.Host.Length == 0 || website.UserInfo.Length != 0 || website.AbsoluteUri.Length > 512))
            throw new ArgumentException("Supply an absolute HTTP or HTTPS website without credentials, up to 512 characters.", nameof(Website));
        if (Authors is { Count: > 16 })
            throw new ArgumentException("Supply up to 16 authors.", nameof(Authors));
        var authors = Authors?.ToArray();
        if (authors is not null)
            foreach (var author in authors)
            {
                ArgumentNullException.ThrowIfNull(author, nameof(Authors));
                Validate(author, nameof(Authors), 128);
            }
        var icon = Icon;
        if (icon is not null && (icon.Width > 1024 || icon.Height > 1024))
            throw new ArgumentException("Supply an About icon up to 1024 pixels per side.", nameof(Icon));
        return this with
        {
            Authors = authors is null ? null : Array.AsReadOnly(authors),
            Comments = NormalizeLines(Comments),
            Credits = NormalizeLines(Credits),
            Icon = icon is null ? null : new DesktopImage(icon.Width, icon.Height, icon.Rgba.Span)
        };
    }

    private static string? NormalizeLines(string? text) => text?.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static void Validate(string? text, string field, int maximum, bool multiline = false)
    {
        if (text is null) return;
        if (multiline) text = NormalizeLines(text)!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > maximum ||
            text.Any(c => char.IsControl(c) && (!multiline || c != '\n')))
            throw new ArgumentException($"Supply nonblank About text up to {maximum} characters.", field);
        try { StrictUtf8.GetByteCount(text); }
        catch (EncoderFallbackException error) { throw new ArgumentException("Supply valid Unicode About text.", field, error); }
    }
}
