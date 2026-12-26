namespace Sharpite;

// Kestrel lives in the optional WebHost assembly. The runtime alone has no
// dependency on the ASP.NET shared framework and never binds a TCP listener.
internal interface ILocalhostServer : IDisposable
{
    Uri Origin { get; }
}

public sealed partial class SharpiteBuilder
{
    internal Func<AssetStore, ILocalhostServer>? LocalhostFactory { get; set; }
    internal bool HasAssetMiddleware => assetMiddleware.Count != 0;

    internal void ValidateLocalhost()
    {
        if (LocalhostFactory is null) return;
        if (ComponentFactory is not null || UpdateFeed is not null || ResourceSchemes.Count != 0 ||
            assetMiddleware.Count != 0 || Definitions.Values.Any(w => w.Remote is not null || w.ResourceSchemeName is not null))
            throw new InvalidOperationException("Localhost requires packaged local pages without Razor, asset middleware, custom resource schemes or updates.");
    }
}

public sealed partial class SharpiteApp
{
    private ILocalhostServer? localhost;
    private readonly Func<AssetStore, ILocalhostServer>? startLocalhost;
    internal Uri? LocalhostOrigin => localhost?.Origin;

    private void StartLocalhost()
    {
        if (startLocalhost is not { } start) return;
        if (Assets.DevelopmentRoot is not null)
            throw new InvalidOperationException("Localhost requires packaged assets. Run the built app outside the development server.");
        localhost = start(Assets);
        var uri = localhost.Origin;
        if (!uri.IsAbsoluteUri || uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            throw new InvalidOperationException("The localhost server did not bind an IPv4 loopback origin.");
    }
}
