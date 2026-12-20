namespace Sharpite;

internal static class WebOrigin
{
    internal static Uri Parse(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length != 0 || uri.Host.Length == 0 || uri.Host is "sharpite.localhost" or "sharpite-assets.localhost" ||
            ResourceScheme.IsResourceHost(uri.IdnHost))
            throw new ArgumentException("Use an HTTPS site or a root-relative app path.", nameof(value));
        return uri;
    }
    internal static string Key(Uri uri) =>
        new UriBuilder(uri.Scheme, uri.IdnHost, uri.Port).Uri.GetLeftPart(UriPartial.Authority);
    internal static bool Matches(Uri a, Uri b) => StringComparer.OrdinalIgnoreCase.Equals(Key(a), Key(b));
}
