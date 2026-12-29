namespace Sharpite;

internal static class OpenerUris
{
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

    internal static bool TryGetHierarchicalPath(Uri address, out string path)
    {
        path = "";
        if (address.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || address.IdnHost.Contains('%')) return false;
        try { path = DesktopHttpRule.NormalPath(address); }
        catch (ArgumentException) { return false; }
        return true;
    }
}
