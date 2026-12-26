using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sharpite;

/// <summary>Opts a packaged desktop app into serving its public assets over loopback HTTP.</summary>
public static class LocalhostExtensions
{
    /// <summary>Serves packaged assets from a dynamically allocated IPv4 loopback address.</summary>
    /// <param name="builder">The desktop application builder.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>Any local process can read the assets. Do not put secrets in frontend assets.</remarks>
    public static SharpiteBuilder UseLocalhost(this SharpiteBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.LocalhostFactory = assets => new LocalhostServer(assets);
        return builder;
    }
}

internal sealed class LocalhostServer : ILocalhostServer
{
    private const string Csp = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "connect-src 'self'; worker-src 'none'; base-uri 'none'; form-action 'self'; " + AssetMiddleware.AssetCsp;
    private readonly IHost host;
    private readonly AssetStore assets;
    private Uri? origin;
    private int disposed;
    public Uri Origin => origin ?? throw new InvalidOperationException("The localhost server is not ready.");

    internal LocalhostServer(AssetStore assets)
    {
        this.assets = assets;
        host = new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureWebHost(web => web
            .UseSetting(WebHostDefaults.PreventHostingStartupKey, "true")
            .UseKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
            })
            .Configure(app => app.Run(RespondAsync)), options => options.SuppressEnvironmentConfiguration = true)
            .Build();
        try
        {
            host.Start();
            var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
            if (addresses is not { Count: 1 } || !Uri.TryCreate(addresses.Single(), UriKind.Absolute, out var address) ||
                address.Scheme != Uri.UriSchemeHttp || address.Host != "127.0.0.1" || address.Port == 0)
                throw new InvalidOperationException("The localhost server did not bind to a unique IPv4 loopback port.");
            Volatile.Write(ref origin, address);
        }
        catch { host.Dispose(); throw; }
    }

    private async Task RespondAsync(HttpContext context)
    {
        var response = context.Response;
        response.Headers.ContentSecurityPolicy = Csp;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.XFrameOptions = "DENY";
        response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        response.Headers.CacheControl = "no-store";
        var request = context.Request;
        var current = Volatile.Read(ref origin);
        if (current is null) { response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }
        var expectedHost = $"127.0.0.1:{current.Port}";
        if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) ||
            request.Headers.Host.Count != 1 || !string.Equals(request.Headers.Host[0], expectedHost, StringComparison.Ordinal) ||
            !AllowedOrigin(request, current) || !AllowedFetch(request))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "GET, HEAD";
            return;
        }
        Uri uri;
        try
        {
            uri = new UriBuilder(current) { Path = request.Path.Value ?? "/", Query = request.QueryString.Value ?? "" }.Uri;
        }
        catch (UriFormatException) { response.StatusCode = StatusCodes.Status400BadRequest; return; }
        var asset = assets.Serve(uri);
        response.StatusCode = asset.Status;
        response.ContentType = asset.Mime;
        response.ContentLength = asset.Bytes.Length;
        if (!HttpMethods.IsHead(request.Method)) await response.Body.WriteAsync(asset.Bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static bool AllowedOrigin(HttpRequest request, Uri current)
    {
        var origins = request.Headers.Origin;
        return origins.Count == 0 || origins.Count == 1 && string.Equals(origins[0], current.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal);
    }

    private static bool AllowedFetch(HttpRequest request)
    {
        var site = request.Headers["Sec-Fetch-Site"];
        var destination = request.Headers["Sec-Fetch-Dest"];
        return (site.Count == 0 || site.Count == 1 && site[0] is "same-origin" or "none") &&
            (destination.Count == 0 || destination.Count == 1 && destination[0] is not ("worker" or "sharedworker" or "serviceworker")) &&
            !request.Headers.ContainsKey("Service-Worker");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { host.StopAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        finally { host.Dispose(); }
    }
}
