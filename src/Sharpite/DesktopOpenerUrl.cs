namespace Sharpite;

internal sealed record OpenerUrlRule(Uri Address, string? BasePath, bool Allowed)
{
    internal static OpenerUrlRule Create(string url, bool descendants, bool allowed)
    {
        var (address, path) = DesktopOpenerUrl.Parse(url);
        if (descendants && (path is null || url.Contains('?') || url.Contains('#')))
            throw new ArgumentException("Supply a hierarchical URL without a query or fragment for a descendant rule.", nameof(url));
        return new(address, descendants ? path : null, allowed);
    }

    internal bool Matches(Uri destination, string? path)
    {
        if (BasePath is null) return Address.AbsoluteUri == destination.AbsoluteUri;
        if (path is null || !WebOrigin.Matches(Address, destination)) return false;
        return path == BasePath || path.Length > BasePath.Length && path.StartsWith(BasePath, StringComparison.Ordinal) &&
            (BasePath.EndsWith('/') || path[BasePath.Length] == '/');
    }
}

internal static class DesktopOpenerUrl
{
    internal static (Uri Address, string? Path) Parse(string? url)
    {
        if (!OpenerUris.TryParse(url, out var address) ||
            !OpenerUris.IsWeb(address) && !OpenerUris.IsExternalScheme(address.Scheme))
            throw new ArgumentException("Supply an absolute URL for an external application without embedded credentials.", nameof(url));

        if (OpenerUris.IsWeb(address) || address.AbsoluteUri.StartsWith(address.Scheme + "://", StringComparison.Ordinal))
        {
            if (!OpenerUris.TryGetHierarchicalPath(address, out var path))
                throw new ArgumentException("Supply an absolute URL with an unambiguous authority and path.", nameof(url));
            return (address, path);
        }
        return (address, null);
    }

    internal static Uri Authorize(string? url, ReadOnlySpan<OpenerUrlRule> rules)
    {
        var (address, path) = Parse(url);
        bool allowed = false;
        foreach (var rule in rules)
        {
            if (!rule.Matches(address, path)) continue;
            if (!rule.Allowed) throw new OpenerAccessException();
            allowed = true;
        }
        return allowed ? address : throw new OpenerAccessException();
    }

    internal static bool Open(Uri address)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10)) return WindowsShell.OpenDefault(address.AbsoluteUri);
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        return Native.sp_open_url(address.AbsoluteUri) != 0;
    }
}
