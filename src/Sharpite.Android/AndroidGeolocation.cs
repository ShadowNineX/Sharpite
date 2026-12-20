using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Android.Content;
using Android.Content.PM;
using Android.Locations;
using Android.OS;

namespace Sharpite.Android;

internal sealed class AndroidGeolocation(SharpiteActivity activity, GeolocationAccess access) : MobileGeolocation(access)
{
    internal const int PermissionRequestCode = 0x5347;
    private const string Coarse = global::Android.Manifest.Permission.AccessCoarseLocation;
    private const string Fine = global::Android.Manifest.Permission.AccessFineLocation;
    private readonly LocationManager? manager = activity.GetSystemService(Context.LocationService) as LocationManager;
    private readonly Handler handler = new(Looper.MainLooper ?? throw new GeolocationUnavailableException());
    private readonly HashSet<LocationWatch> watches = [];
    private PermissionRequest? permissionRequest;
    private bool CanUseGeolocation => activity.CanUseGeolocation;

    protected override Task<GeolocationPermission> CheckPermissionsCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CurrentPermission());
    }

    protected override Task<GeolocationPermission> RequestPermissionsCoreAsync(bool precise, CancellationToken cancellationToken) =>
        activity.OnUiThread(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (permissionRequest is { } pending)
            {
                if (precise && !pending.Precise) throw new GeolocationUnavailableException();
                return pending.Completion.Task.WaitAsync(cancellationToken);
            }
            if (!CanUseGeolocation || !activity.HasWindowFocus) throw new GeolocationUnavailableException();
            var current = CurrentPermission();
            if (current is GeolocationPermission.Unavailable or GeolocationPermission.Precise ||
                !precise && current == GeolocationPermission.Approximate)
                return Task.FromResult(current);

            var request = new PermissionRequest(precise);
            permissionRequest = request;
            try
            {
                // Android 12+ expects both permissions in the same precise-location prompt.
                activity.RequestPermissions(precise ? [Coarse, Fine] : [Coarse], PermissionRequestCode);
            }
            catch (Java.Lang.SecurityException)
            {
                permissionRequest = null;
                throw new GeolocationDeniedException();
            }
            catch
            {
                permissionRequest = null;
                throw;
            }
            // Cancel the managed wait. Android still owns any visible permission dialog.
            return request.Completion.Task.WaitAsync(cancellationToken);
        });

    internal void CompletePermissionRequest()
    {
        var request = permissionRequest;
        permissionRequest = null;
        request?.Completion.TrySetResult(CurrentPermission());
    }

    protected override async IAsyncEnumerable<GeolocationPosition> WatchCoreAsync(GeolocationOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var watch = await activity.OnUiThread(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(StartWatch(options));
        }).ConfigureAwait(false);
        using var cancellation = cancellationToken.Register(() => activity.RunOnUiThread(() => watch.Close()));
        try
        {
            await foreach (var position in watch.Readings.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                watch.ThrowIfFailed();
                if (CurrentPermission() != watch.Permission) throw new GeolocationDeniedException();
                yield return position;
            }
        }
        finally
        {
            await activity.OnUiThread(() =>
            {
                watch.Close();
                return Task.FromResult(true);
            }).ConfigureAwait(false);
        }
    }

    internal void StopWatches()
    {
        foreach (var watch in watches.ToArray()) watch.Close(new GeolocationUnavailableException());
    }

    internal void Destroy()
    {
        StopWatches();
        var request = permissionRequest;
        permissionRequest = null;
        request?.Completion.TrySetResult(GeolocationPermission.Unavailable);
        handler.Dispose();
    }

    private GeolocationPermission CurrentPermission()
    {
        if (manager is null) return GeolocationPermission.Unavailable;
        if (activity.CheckSelfPermission(Fine) == Permission.Granted) return GeolocationPermission.Precise;
        return activity.CheckSelfPermission(Coarse) == Permission.Granted
            ? GeolocationPermission.Approximate : GeolocationPermission.NotGranted;
    }

    private LocationWatch StartWatch(GeolocationOptions options)
    {
        if (!CanUseGeolocation || manager is null) throw new GeolocationUnavailableException();
        var permission = CurrentPermission();
        if (permission == GeolocationPermission.NotGranted) throw new GeolocationDeniedException();
        if (OperatingSystem.IsAndroidVersionAtLeast(28) && !manager.IsLocationEnabled)
            throw new GeolocationUnavailableException();

        var available = manager.GetProviders(enabledOnly: true);
        var gps = available.Contains(LocationManager.GpsProvider) &&
            (permission == GeolocationPermission.Precise || OperatingSystem.IsAndroidVersionAtLeast(31))
            ? LocationManager.GpsProvider : null;
        var network = available.Contains(LocationManager.NetworkProvider) ? LocationManager.NetworkProvider : null;
        var fused = OperatingSystem.IsAndroidVersionAtLeast(31) && available.Contains(LocationManager.FusedProvider)
            ? LocationManager.FusedProvider : null;
        var provider = options.EnableHighAccuracy && permission == GeolocationPermission.Precise
            ? gps ?? fused ?? network
            : fused ?? network ?? gps;
        if (provider is null) throw new GeolocationUnavailableException();

        var watch = new LocationWatch(this, manager, provider, permission);
        watches.Add(watch);
        try { watch.Start(options.MaximumAgeMilliseconds > 0); }
        catch (Java.Lang.SecurityException)
        {
            watch.Close();
            throw new GeolocationDeniedException();
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            watch.Close();
            throw new GeolocationUnavailableException();
        }
        catch
        {
            watch.Close();
            throw;
        }
        return watch;
    }

    private sealed class PermissionRequest(bool precise)
    {
        internal bool Precise { get; } = precise;
        internal TaskCompletionSource<GeolocationPermission> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Both location callbacks and permission checks run on the main looper.
    private sealed class LocationWatch(AndroidGeolocation owner, LocationManager manager, string provider,
        GeolocationPermission permission) : Java.Lang.Object, ILocationListener, Java.Lang.IRunnable
    {
        private readonly Channel<GeolocationPosition> readings = Channel.CreateBounded<GeolocationPosition>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
        private bool closed;
        private Exception? failure;

        internal GeolocationPermission Permission { get; } = permission;
        internal ChannelReader<GeolocationPosition> Readings => readings.Reader;

        internal void ThrowIfFailed()
        {
            if (Volatile.Read(ref failure) is { } error) throw error;
        }

        internal void Start(bool allowCached)
        {
            manager.RequestLocationUpdates(provider, 1000, 0, this, Looper.MainLooper);
            if (allowCached)
            {
                using var cached = manager.GetLastKnownLocation(provider);
                if (cached is not null) OnLocationChanged(cached);
            }
            if (!closed && !owner.handler.PostDelayed(this, 1000)) throw new GeolocationUnavailableException();
        }

        public void Run()
        {
            if (!CanRead()) return;
            if (!owner.handler.PostDelayed(this, 1000)) Close(new GeolocationUnavailableException());
        }

        public void OnLocationChanged(Location location)
        {
            if (!CanRead() || !location.HasAccuracy) return;
            double? altitudeAccuracy = null;
            if (OperatingSystem.IsAndroidVersionAtLeast(26) && location.HasVerticalAccuracy)
                altitudeAccuracy = Finite(location.VerticalAccuracyMeters);
            readings.Writer.TryWrite(new(location.Latitude, location.Longitude, location.Accuracy,
                location.HasAltitude ? Finite(location.Altitude) : null, altitudeAccuracy,
                location.HasBearing ? Finite(location.Bearing) : null, location.HasSpeed ? Finite(location.Speed) : null,
                location.Time));
        }

        public void OnProviderDisabled(string provider) => Close(new GeolocationUnavailableException());

        public void OnProviderEnabled(string provider) { }

        public void OnStatusChanged(string? provider, Availability status, Bundle? extras) { }

        private bool CanRead()
        {
            if (closed) return false;
            if (owner.CurrentPermission() != Permission)
                Close(new GeolocationDeniedException());
            else if (!owner.CanUseGeolocation || !manager.IsProviderEnabled(provider) ||
                OperatingSystem.IsAndroidVersionAtLeast(28) && !manager.IsLocationEnabled)
                Close(new GeolocationUnavailableException());
            return !closed;
        }

        internal void Close(Exception? error = null)
        {
            if (closed) return;
            closed = true;
            Volatile.Write(ref failure, error);
            owner.handler.RemoveCallbacks(this);
            owner.watches.Remove(this);
            try { manager.RemoveUpdates(this); }
            catch (Java.Lang.SecurityException) { /* Android may already have revoked its registration. */ }
            finally { readings.Writer.TryComplete(error); }
        }

        private static double? Finite(double value) => double.IsFinite(value) ? value : null;
    }
}
