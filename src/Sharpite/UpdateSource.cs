using System.Net;

namespace Sharpite;

/// <summary>Identifies the installed application and package for update discovery.</summary>
/// <param name="AppId">The application ID used in signed manifests.</param>
/// <param name="Target">The current package target, such as <c>linux-x64-appimage</c>.</param>
/// <param name="CurrentVersion">The installed semantic version.</param>
public sealed record UpdateCheck(string AppId, string Target, string CurrentVersion);

/// <summary>Locates a publisher-signed manifest for the current package.</summary>
public abstract class UpdateSource
{
    private protected UpdateSource() { }

    /// <summary>Uses the same HTTPS manifest URL for every check.</summary>
    /// <param name="feed">The HTTPS address of the signed manifest.</param>
    /// <returns>A source for that manifest.</returns>
    public static UpdateSource Https(Uri feed)
    {
        RequireHttps(feed);
        return new ResolvedSource((_, _) => ValueTask.FromResult<Uri?>(feed));
    }

    /// <summary>Uses app-provided discovery to find a signed HTTPS manifest.</summary>
    /// <param name="resolve">Returns a manifest URL or null if this source has no release for the request.</param>
    /// <returns>A source using the supplied discovery callback.</returns>
    public static UpdateSource Resolve(Func<UpdateCheck, CancellationToken, ValueTask<Uri?>> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        return new ResolvedSource(resolve);
    }

    /// <summary>Discovers a Sharpite-signed sidecar through a Wails update manifest.</summary>
    /// <param name="endpoint">The Wails manifest URL, optionally containing Wails placeholders.</param>
    /// <param name="channel">The optional Wails channel to request.</param>
    /// <returns>A source that treats Wails metadata as discovery only.</returns>
    public static UpdateSource Wails(Uri endpoint, string? channel = null) => new WailsUpdateSource(endpoint, channel);

    internal abstract ValueTask<UpdateManifestLocation?> LocateAsync(UpdateCheck check, UpdateHttp http, CancellationToken token);
    internal virtual ConfigureUpdateRequest? ConfigureArtifactRequest(Uri uri) => null;
    internal virtual bool CanFallbackAfterHttpError(HttpStatusCode? status) => true;

    internal static UpdateSource[] Snapshot(IEnumerable<UpdateSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var copy = sources.ToArray();
        if (copy.Length == 0 || copy.Any(source => source is null))
            throw new ArgumentException("Supply at least one update source.", nameof(sources));
        return copy;
    }

    private static void RequireHttps(Uri feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (!UpdateManifest.IsHttps(feed)) throw new ArgumentException("An HTTPS update feed is required.", nameof(feed));
    }

    private sealed class ResolvedSource(Func<UpdateCheck, CancellationToken, ValueTask<Uri?>> resolve) : UpdateSource
    {
        internal override async ValueTask<UpdateManifestLocation?> LocateAsync(UpdateCheck check, UpdateHttp http, CancellationToken token)
        {
            if (await resolve(check, token).ConfigureAwait(false) is not { } uri) return null;
            RequireHttps(uri);
            return new(uri);
        }
    }
}

internal sealed record UpdateManifestLocation(Uri Uri, ConfigureUpdateRequest? Configure = null, string? ReleaseVersion = null,
    bool AllowMissing = false, Uri? ArtifactUri = null, long? ArtifactSize = null);
