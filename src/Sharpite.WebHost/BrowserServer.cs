using System.Net;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Sharpite;

/// <summary>Hosts a packaged frontend and its explicitly granted bindings without native windows.</summary>
public static class BrowserServerExtensions
{
    /// <summary>Registers a headless, authenticated application in an ASP.NET Core host.</summary>
    /// <param name="services">The ASP.NET Core service collection.</param>
    /// <param name="application">The shared application services and generated binding registrations.</param>
    /// <param name="origin">Exact public HTTPS origin, or an HTTP loopback origin for development.</param>
    /// <param name="grants">Exact generated method and event names available to authenticated clients.</param>
    /// <returns>The ASP.NET Core service collection.</returns>
    public static IServiceCollection AddSharpiteServer(this IServiceCollection services, SharpiteBuilder application,
        Uri origin, params string[] grants)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(grants);
        if (!origin.IsAbsoluteUri || origin.Host.Length == 0 || origin.UserInfo.Length != 0 ||
            origin.PathAndQuery != "/" || origin.Fragment.Length != 0 || origin.Port == 0 ||
            !(origin.Scheme == "https" || origin.Scheme == "http" && origin.IsLoopback))
            throw new ArgumentException("Supply an exact HTTPS origin or an HTTP loopback origin.", nameof(origin));
        if (services.Any(d => d.ServiceType == typeof(BrowserHost)))
            throw new InvalidOperationException("Only one Sharpite server can be mapped per web host.");
        if (application.LocalhostFactory is not null || application.ComponentFactory is not null ||
            application.ResourceSchemes.Count != 0 || application.HasAssetMiddleware)
            throw new InvalidOperationException("The browser server serves packaged HTML and Vite assets directly.");
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        var exports = application.Exports.ToHashSet();
        foreach (var name in grants)
        {
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith(DesktopMethod.Prefix, StringComparison.Ordinal) ||
                !(GeneratedBindings.IsEvent(name) || GeneratedBindings.Find(name, exports) is not null))
                throw new ArgumentException("Every grant must name an exposed method or generated event.", nameof(grants));
            allowed.Add(name);
        }
        application.Services.AddScoped<BrowserClient>();
        services.AddSingleton(_ => new BrowserHost(application.BuildHost(), WebOrigin.Key(origin), exports, allowed));
        services.AddHostedService<BrowserLifetime>();
        return services;
    }

    /// <summary>Maps authenticated packaged assets and the same-origin WebSocket endpoint at the application root.</summary>
    /// <param name="app">The ASP.NET Core app configured with authentication and authorization.</param>
    /// <returns>The route builder for applying additional policies.</returns>
    public static IEndpointConventionBuilder MapSharpite(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var host = app.Services.GetRequiredService<BrowserHost>();
        app.UseWebSockets();
        return app.MapMethods("/{**path}", ["GET", "HEAD", "CONNECT"], new RequestDelegate(host.HandleAsync))
            .RequireAuthorization();
    }
}

internal sealed class BrowserLifetime(BrowserHost host) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => host.StartAsync(cancellationToken);
    public Task StopAsync(CancellationToken cancellationToken) => host.StopAsync(cancellationToken);
}

internal sealed class BrowserHost(IHost host, string origin, IReadOnlySet<Type> exports, IReadOnlySet<string> grants)
    : IAsyncDisposable
{
    private readonly byte[] bridge = Encoding.UTF8.GetBytes(BridgeScript.Build([origin], "", server: true));
    private AssetStore? assets;

    internal Task StartAsync(CancellationToken token)
    {
        assets = AssetStore.Load(false);
        if (assets.DevelopmentRoot is not null)
            throw new InvalidOperationException("Use packaged assets for the browser server.");
        return host.StartAsync(token);
    }

    internal Task StopAsync(CancellationToken token) => host.StopAsync(token);

    private bool MatchesEndpoint(HttpContext context)
    {
        var request = context.Request;
        if (request.Scheme == "http" &&
            (context.Connection.LocalIpAddress is not { } local || !IPAddress.IsLoopback(local) ||
             context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer))) return false;
        var authority = request.Scheme + "://" + request.Host.Value;
        if (string.Equals(authority, origin, StringComparison.OrdinalIgnoreCase)) return true;
        // Browsers normally omit the default port. Other clients can include it.
        return new Uri(origin).IsDefaultPort &&
            string.Equals(authority, origin + (request.IsHttps ? ":443" : ":80"), StringComparison.OrdinalIgnoreCase);
    }

    internal async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "private, no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        response.Headers["Referrer-Policy"] = "no-referrer";
        if (context.User.Identity?.IsAuthenticated != true || !MatchesEndpoint(context) ||
            request.PathBase.HasValue || request.Headers.Origin.Count > 1 ||
            request.Headers.Origin.Count == 1 && request.Headers.Origin[0] != origin)
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (request.Path == "/_sharpite/socket")
        {
            if (request.Headers.Origin.Count != 1 || request.QueryString.HasValue || !context.WebSockets.IsWebSocketRequest)
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var expiry = context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc;
            var lifetime = TimeSpan.FromMinutes(30);
            if (expiry is { } deadline)
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining < lifetime) lifetime = remaining;
            }
            if (lifetime <= TimeSpan.Zero) { response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            var stopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
            timeout.CancelAfter(lifetime);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await new BrowserConnection(host.Services, exports, grants, context.User, socket).RunAsync(timeout.Token);
            return;
        }
        if (context.WebSockets.IsWebSocketRequest || HttpMethods.IsConnect(request.Method) ||
            request.Headers.ContainsKey("Service-Worker"))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var uri = new Uri(origin + request.Path.ToUriComponent());
        var asset = request.Path == "/_sharpite/browser.js" ? new Asset(200, "text/javascript", bridge)
            : uri.AbsolutePath.StartsWith("/_sharpite/", StringComparison.Ordinal) ? Asset.Missing : assets!.Serve(uri);
        response.Headers.ContentSecurityPolicy = EmbeddedWebView.ContentSecurityPolicy + "; worker-src 'none'; connect-src 'self' " +
            "ws" + origin["http".Length..];
        response.StatusCode = asset.Status;
        response.ContentType = asset.Mime;
        response.ContentLength = asset.Bytes.Length;
        if (!HttpMethods.IsHead(request.Method)) await response.Body.WriteAsync(asset.Bytes, context.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        assets?.Dispose();
        await ((IAsyncDisposable)host).DisposeAsync();
    }
}
