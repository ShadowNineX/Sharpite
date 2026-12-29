using System.Net;
using System.Security.Cryptography;

namespace Sharpite;

/// <summary>Checks an application release feed and verifies downloads with a pinned publisher key.</summary>
public sealed class AppUpdater
{
    private static readonly HttpClient transport = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly string appId;
    private readonly string target;
    private readonly UpdateSource[] sources;
    private readonly UpdateCheck check;
    private readonly byte[] publicKey;
    private readonly UpdateVersion installedVersion;
    private readonly UpdateHttp http;

    internal string AppId => appId;
    internal string Target => target;

    /// <summary>Configures a release feed for an application and distribution target.</summary>
    /// <param name="appId">The application identifier used when signing releases.</param>
    /// <param name="target">The publisher's distribution target, such as <c>linux-x64-appimage</c>.</param>
    /// <param name="currentVersion">The installed application's semantic version.</param>
    /// <param name="feed">The HTTPS address of the signed release manifest.</param>
    /// <param name="publisherPublicKeyPem">The publisher's P-256 public key as a SubjectPublicKeyInfo PEM.</param>
    public AppUpdater(string appId, string target, string currentVersion, Uri feed, string publisherPublicKeyPem)
        : this(appId, target, currentVersion, feed, publisherPublicKeyPem, transport) { }

    internal AppUpdater(string appId, string target, string currentVersion, Uri feed, string publisherPublicKeyPem,
        HttpClient client)
        : this(appId, target, currentVersion, [UpdateSource.Https(feed)], publisherPublicKeyPem, client) { }

    /// <summary>Configures an updater with ordered release discovery sources.</summary>
    /// <param name="appId">The application ID used when signing releases.</param>
    /// <param name="target">The distribution target used in release manifests.</param>
    /// <param name="currentVersion">The installed semantic version.</param>
    /// <param name="sources">The discovery sources to try in preference order.</param>
    /// <param name="publisherPublicKeyPem">The publisher's P-256 public key as a SubjectPublicKeyInfo PEM.</param>
    /// <returns>An updater that verifies manifests from those sources with the pinned key.</returns>
    public static AppUpdater FromSources(string appId, string target, string currentVersion, IEnumerable<UpdateSource> sources,
        string publisherPublicKeyPem) => new(appId, target, currentVersion, sources, publisherPublicKeyPem, transport);

    internal AppUpdater(string appId, string target, string currentVersion, IEnumerable<UpdateSource> sources,
        string publisherPublicKeyPem, HttpClient client)
    {
        if (!UpdateManifest.ValidId(appId)) throw new ArgumentException("Invalid application ID.", nameof(appId));
        if (!UpdateManifest.ValidId(target)) throw new ArgumentException("Invalid distribution target.", nameof(target));
        ArgumentNullException.ThrowIfNull(publisherPublicKeyPem);
        var pem = publisherPublicKeyPem.AsSpan().Trim();
        if (!PemEncoding.TryFind(pem, out var fields) || fields.Location.GetOffsetAndLength(pem.Length) != (0, pem.Length) ||
            !pem[fields.Label].SequenceEqual("PUBLIC KEY"))
            throw new ArgumentException("A P-256 public key in SubjectPublicKeyInfo PEM format is required.", nameof(publisherPublicKeyPem));
        publicKey = Convert.FromBase64String(pem[fields.Base64Data].ToString());
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out var read);
        if (read != publicKey.Length) throw new CryptographicException("Unexpected data after the update public key.");
        UpdateManifest.RequireP256(key);
        installedVersion = UpdateVersion.Parse(currentVersion);
        this.appId = appId;
        this.target = target;
        this.sources = UpdateSource.Snapshot(sources);
        check = new(appId, target, currentVersion);
        http = new(client);
    }

    /// <summary>Checks for a newer verified release of this app and target.</summary>
    /// <param name="cancellationToken">Cancels the HTTPS check.</param>
    /// <returns>The first verified newer release, or null when a successful check finds no newer release.</returns>
    public async Task<AppUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        List<Exception>? unavailable = null;
        var checkedSource = false;
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (await CheckSourceAsync(source, token).ConfigureAwait(false) is { } update) return update;
                checkedSource = true;
            }
            catch (Exception ex) when (sources.Length > 1 &&
                (ex is HttpRequestException httpError && source.CanFallbackAfterHttpError(httpError.StatusCode) ||
                 ex is IOException && ex is not InvalidDataException))
            {
                (unavailable ??= []).Add(ex);
            }
        }
        if (!checkedSource && unavailable is not null) throw new AggregateException("No update source could be reached.", unavailable);
        return null;
    }

    private async Task<AppUpdate?> CheckSourceAsync(UpdateSource source, CancellationToken token)
    {
        var location = await source.LocateAsync(check, http, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (location is null) return null;
        using var response = await http.GetAsync(location.Uri, token, location.Configure,
            location.AllowMissing ? HttpStatusCode.NotFound : null).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var bytes = await UpdateHttp.ReadLimitedAsync(response, UpdateManifest.MaximumEnvelopeBytes, "update manifest", token).ConfigureAwait(false);

        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out _);
        var manifest = UpdateManifest.Verify(bytes.Span, key);
        var (version, uri, hash) = manifest.Validate();
        if (manifest.AppId != appId || manifest.Target != target)
            throw new InvalidDataException("The signed release is for a different application or distribution target.");
        if (location.ReleaseVersion is { } expected && manifest.Version != expected)
            throw new InvalidDataException("The signed release version does not match the discovery metadata.");
        if (location.ArtifactUri is { } artifact && uri != artifact)
            throw new InvalidDataException("The signed artifact URL does not match the discovery metadata.");
        if (location.ArtifactSize is { } size && manifest.Size != size)
            throw new InvalidDataException("The signed artifact size does not match the discovery metadata.");
        token.ThrowIfCancellationRequested();
        return version.CompareTo(installedVersion) > 0
            ? new AppUpdate(this, manifest.Version, manifest.Size, manifest.Notes, uri, hash, source, bytes) : null;
    }

    /// <summary>Downloads a verified release to a new file in an app-controlled directory.</summary>
    /// <param name="update">The release returned by this updater's <see cref="CheckAsync"/>.</param>
    /// <param name="destination">A new file path. Its parent directory must already exist.</param>
    /// <param name="progress">Receives the number of bytes downloaded, before final verification.</param>
    /// <param name="cancellationToken">Cancels the download before the verified file is moved into place.</param>
    /// <returns>A task that completes after size and digest verification and publication of the file.</returns>
    public async Task DownloadAsync(AppUpdate update, string destination, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (!ReferenceEquals(update.Updater, this))
            throw new ArgumentException("The release must come from this updater.", nameof(update));
        var path = Path.GetFullPath(destination);
        if (Path.Exists(path)) throw new IOException("The update destination already exists.");
        var directory = Path.GetDirectoryName(path) ?? throw new ArgumentException("Expected a file path.", nameof(destination));
        var pending = Path.Combine(directory, $".sharpite-update-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var token = timeout.Token;
        var pendingCreated = false;
        try
        {
            using var response = await http.GetAsync(update.Uri, token, update.Source?.ConfigureArtifactRequest(update.Uri)).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long length && length != update.Size)
                throw new InvalidDataException("The downloaded update has the wrong size.");
            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (var file = new FileStream(pending, options))
            {
                pendingCreated = true;
                await CopyVerifiedAsync(update, body, file, progress, token).ConfigureAwait(false);
                await file.FlushAsync(token).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pending, path);
            pendingCreated = false;
        }
        finally
        {
            if (pendingCreated) File.Delete(pending);
        }
    }

    private static async Task CopyVerifiedAsync(AppUpdate update, Stream source, Stream destination,
        IProgress<long>? progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long received = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (count > update.Size - received) throw new InvalidDataException("The downloaded update has the wrong size.");
            hash.AppendData(buffer.AsSpan(0, count));
            await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            received += count;
            progress?.Report(received);
        }
        if (received != update.Size) throw new InvalidDataException("The downloaded update has the wrong size.");
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), update.Hash))
            throw new InvalidDataException("The downloaded update digest is invalid.");
    }

}

/// <summary>An authenticated release offered by an <see cref="AppUpdater"/>.</summary>
public sealed class AppUpdate
{
    /// <summary>Gets the semantic release version.</summary>
    public string Version { get; }
    /// <summary>Gets the download size in bytes.</summary>
    public long Size { get; }
    /// <summary>Gets the publisher's optional release notes.</summary>
    public string? Notes { get; }

    internal AppUpdater Updater { get; }
    internal Uri Uri { get; }
    internal byte[] Hash { get; }
    internal UpdateSource? Source { get; }
    // Keep the original envelope so a separate update host can verify it against its own trust configuration.
    internal ReadOnlyMemory<byte> SignedEnvelope { get; }

    internal AppUpdate(AppUpdater updater, string version, long size, string? notes, Uri uri, byte[] hash,
        UpdateSource? source = null, ReadOnlyMemory<byte> signedEnvelope = default) =>
        (Updater, Version, Size, Notes, Uri, Hash, Source, SignedEnvelope) =
        (updater, version, size, notes, uri, hash, source, signedEnvelope);
}
