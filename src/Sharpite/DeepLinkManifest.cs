namespace Sharpite;

/// <summary>Produces protocol declaration snippets for opt-in application packaging. These methods do not install them.</summary>
public static class DeepLinkManifest
{
    private static string Scheme(string scheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        if (!Uri.CheckSchemeName(scheme)) throw new ArgumentException("Invalid URI scheme.", nameof(scheme));
        return scheme.ToLowerInvariant();
    }
    /// <summary>Creates a full-trust Windows MSIX protocol extension for an application with the uap10 namespace declared.</summary>
    /// <param name="scheme">URI scheme between 2 and 2048 characters.</param>
    /// <returns>XML fragment for the application extensions element.</returns>
    public static string Windows(string scheme)
    {
        scheme = Scheme(scheme);
        if (scheme.Length is < 2 or > 2048)
            throw new ArgumentOutOfRangeException(nameof(scheme), "Windows MSIX protocol names require 2 to 2048 characters.");
        return $"<uap10:Extension Category=\"windows.protocol\"><uap10:Protocol Name=\"{scheme}\" Parameters=\"&quot;%1&quot;\" /></uap10:Extension>";
    }
    /// <summary>Creates an Info.plist URL type XML fragment.</summary>
    /// <param name="scheme">URI scheme.</param><returns>XML fragment for CFBundleURLTypes.</returns>
    public static string MacOS(string scheme) => $"<dict><key>CFBundleURLSchemes</key><array><string>{Scheme(scheme)}</string></array></dict>";
    /// <summary>Creates desktop-entry keys for a protocol handler.</summary>
    /// <param name="scheme">URI scheme.</param><param name="executable">Absolute executable path.</param><returns>Desktop-entry lines.</returns>
    public static string Linux(string scheme, string executable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        if (!executable.StartsWith('/') || executable.IndexOfAny(['\n', '\r', '\0', '"', '\\', '$', '`', '%']) >= 0)
            throw new ArgumentException("Use an absolute executable path without desktop-entry metacharacters.", nameof(executable));
        return $"Exec=\"{executable}\" %u\nMimeType=x-scheme-handler/{Scheme(scheme)};\n";
    }
}
