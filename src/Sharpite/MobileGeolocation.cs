using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Sharpite;

/// <summary>Location operations a mobile host can grant independently.</summary>
[Flags]
public enum GeolocationAccess
{
    /// <summary>No location operations.</summary>
    None = 0,
    /// <summary>Inspect the operating system's foreground location permission.</summary>
    CheckPermission = 1,
    /// <summary>Request the operating system's foreground location permission.</summary>
    RequestPermission = 2,
    /// <summary>Request a single location fix.</summary>
    Read = 4,
    /// <summary>Subscribe to a foreground stream of location fixes.</summary>
    Watch = 8,
    /// <summary>All location operations.</summary>
    All = CheckPermission | RequestPermission | Read | Watch
}

/// <summary>The location authorization and accuracy currently available from the system.</summary>
public enum GeolocationPermission
{
    /// <summary>The system has not granted foreground access.</summary>
    [JsonStringEnumMemberName("notGranted")] NotGranted,
    /// <summary>The system permits approximate location.</summary>
    [JsonStringEnumMemberName("approximate")] Approximate,
    /// <summary>The system permits precise location.</summary>
    [JsonStringEnumMemberName("precise")] Precise,
    /// <summary>The system location service is unavailable.</summary>
    [JsonStringEnumMemberName("unavailable")] Unavailable
}

/// <summary>Controls location freshness, accuracy preference and wait time.</summary>
public sealed record GeolocationOptions
{
    /// <summary>Prefers the device's high-accuracy provider when the system has granted precise access.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnableHighAccuracy { get; init; }

    /// <summary>The maximum wait for each fix, from 1 to 29000 milliseconds. Defaults to 10000.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int TimeoutMilliseconds { get; init; } = 10_000;

    /// <summary>The oldest cached fix to accept at startup, in milliseconds. Defaults to fresh fixes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MaximumAgeMilliseconds { get; init; }
}

/// <summary>A position delivered by the native location service.</summary>
/// <param name="Latitude">Latitude in degrees.</param>
/// <param name="Longitude">Longitude in degrees.</param>
/// <param name="Accuracy">Horizontal accuracy in meters.</param>
/// <param name="Altitude">Altitude in meters, when available.</param>
/// <param name="AltitudeAccuracy">Vertical accuracy in meters, when available.</param>
/// <param name="Heading">Course in degrees clockwise from north, when available.</param>
/// <param name="Speed">Speed in meters per second, when available.</param>
/// <param name="Timestamp">Time of the fix, in Unix milliseconds.</param>
public sealed record GeolocationPosition(double Latitude, double Longitude, double Accuracy, double? Altitude,
    double? AltitudeAccuracy, double? Heading, double? Speed, double Timestamp);

/// <summary>The app or operating system has denied the location operation.</summary>
public sealed class GeolocationDeniedException() : JsException("geolocation_denied", "This location operation is not authorized.");

/// <summary>The foreground host or operating system location service is unavailable.</summary>
public sealed class GeolocationUnavailableException() : JsException("geolocation_unavailable", "The location service is unavailable.");

/// <summary>The native location service did not supply an acceptable fix before the deadline.</summary>
public sealed class GeolocationTimeoutException() : JsException("geolocation_timeout", "No location fix arrived before the deadline.");

/// <summary>Provides authorized location operations for a foreground mobile host.</summary>
/// <remarks>Expose this service explicitly to the local page. Position requests never open a permission prompt.</remarks>
public interface IMobileGeolocation
{
    /// <summary>Checks the system location authorization without displaying a permission prompt.</summary>
    [JsThrows<GeolocationDeniedException>, JsThrows<GeolocationUnavailableException>]
    Task<GeolocationPermission> CheckPermissionsAsync(CancellationToken cancellationToken = default);

    /// <summary>Requests foreground location authorization if the platform permits a prompt.</summary>
    /// <param name="precise">Whether Android also requests precise access. iOS presents the system's accuracy choices.</param>
    /// <param name="cancellationToken">Cancels the managed wait. The operating system controls any visible prompt.</param>
    [JsThrows<GeolocationDeniedException>, JsThrows<GeolocationUnavailableException>]
    Task<GeolocationPermission> RequestPermissionsAsync(bool precise = false, CancellationToken cancellationToken = default);

    /// <summary>Returns the next location fix accepted by the requested freshness and timeout options.</summary>
    [JsThrows<GeolocationDeniedException>, JsThrows<GeolocationUnavailableException>, JsThrows<GeolocationTimeoutException>]
    Task<GeolocationPosition> GetCurrentPositionAsync(GeolocationOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Streams location fixes until the watch is canceled or the foreground service ends.</summary>
    [JsThrows<GeolocationDeniedException>, JsThrows<GeolocationUnavailableException>, JsThrows<GeolocationTimeoutException>]
    IAsyncEnumerable<GeolocationPosition> WatchPositionAsync(GeolocationOptions? options = null,
        CancellationToken cancellationToken = default);
}

internal abstract class MobileGeolocation : IMobileGeolocation
{
    private readonly GeolocationAccess access;

    protected MobileGeolocation(GeolocationAccess access)
    {
        if ((access & ~GeolocationAccess.All) != 0) throw new ArgumentOutOfRangeException(nameof(access));
        this.access = access;
    }

    public Task<GeolocationPermission> CheckPermissionsAsync(CancellationToken cancellationToken)
    {
        Require(GeolocationAccess.CheckPermission, cancellationToken);
        return CheckPermissionsCoreAsync(cancellationToken);
    }

    public Task<GeolocationPermission> RequestPermissionsAsync(bool precise, CancellationToken cancellationToken)
    {
        Require(GeolocationAccess.RequestPermission, cancellationToken);
        return RequestPermissionsCoreAsync(precise, cancellationToken);
    }

    public async Task<GeolocationPosition> GetCurrentPositionAsync(GeolocationOptions? options, CancellationToken cancellationToken)
    {
        Require(GeolocationAccess.Read, cancellationToken);
        await foreach (var position in Observe(options ?? new(), cancellationToken).ConfigureAwait(false))
            return position;
        throw new GeolocationUnavailableException();
    }

    public IAsyncEnumerable<GeolocationPosition> WatchPositionAsync(GeolocationOptions? options, CancellationToken cancellationToken)
    {
        Require(GeolocationAccess.Watch, cancellationToken);
        return Observe(options ?? new(), cancellationToken);
    }

    private async IAsyncEnumerable<GeolocationPosition> Observe(GeolocationOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.TimeoutMilliseconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.TimeoutMilliseconds, 29_000);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaximumAgeMilliseconds);

        var oldest = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - options.MaximumAgeMilliseconds;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var readings = WatchCoreAsync(options, deadline.Token).GetAsyncEnumerator(deadline.Token);
        while (true)
        {
            bool available;
            try
            {
                deadline.CancelAfter(options.TimeoutMilliseconds);
                do
                {
                    available = await readings.MoveNextAsync().ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                } while (available && !Accept(readings.Current, oldest));
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new GeolocationTimeoutException();
            }
            finally { deadline.CancelAfter(Timeout.Infinite); }

            if (!available) yield break;
            yield return readings.Current;
        }
    }

    private static bool Accept(GeolocationPosition reading, long oldest) => double.IsFinite(reading.Timestamp) &&
        reading.Timestamp >= oldest &&
        reading.Latitude is >= -90 and <= 90 && reading.Longitude is >= -180 and <= 180 &&
        reading.Accuracy >= 0 && double.IsFinite(reading.Accuracy);

    private void Require(GeolocationAccess operation, CancellationToken cancellationToken)
    {
        if ((access & operation) == 0) throw new GeolocationDeniedException();
        cancellationToken.ThrowIfCancellationRequested();
    }

    protected abstract Task<GeolocationPermission> CheckPermissionsCoreAsync(CancellationToken cancellationToken);
    protected abstract Task<GeolocationPermission> RequestPermissionsCoreAsync(bool precise, CancellationToken cancellationToken);
    protected abstract IAsyncEnumerable<GeolocationPosition> WatchCoreAsync(GeolocationOptions options, CancellationToken cancellationToken);
}
