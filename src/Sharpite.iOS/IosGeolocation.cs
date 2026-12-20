using System.Runtime.CompilerServices;
using System.Threading.Channels;
using CoreLocation;
using Foundation;
using UIKit;

namespace Sharpite.iOS;

internal sealed class IosGeolocation(SharpiteViewController controller, GeolocationAccess access) : MobileGeolocation(access)
{
    private const int MaxWatches = 8;
    private readonly HashSet<LocationWatch> watches = [];
    private readonly SemaphoreSlim permissionGate = new(1);
    private PermissionPrompt? prompt;
    private UIWindowScene? observedScene;
    private NSObject? backgroundObserver;

    protected override async Task<GeolocationPermission> CheckPermissionsCoreAsync(CancellationToken cancellationToken)
    {
        if (!await ServicesEnabledAsync(cancellationToken).ConfigureAwait(false)) return GeolocationPermission.Unavailable;
        return await controller.RunGeolocationAsync(scene =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsActive(scene)) return GeolocationPermission.Unavailable;
            using var manager = new CLLocationManager();
            return PermissionOf(manager);
        }).ConfigureAwait(false);
    }

    protected override async Task<GeolocationPermission> RequestPermissionsCoreAsync(bool precise, CancellationToken cancellationToken)
    {
        // Core Location offers the system's accuracy choices in the initial prompt.
        // Temporary full-accuracy authorization requires an app-defined purpose key.
        await permissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await ServicesEnabledAsync(cancellationToken).ConfigureAwait(false)) return GeolocationPermission.Unavailable;
            var pending = await controller.RunGeolocationAsync(scene =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return IsActive(scene) ? StartPrompt(scene!) : Task.FromResult(GeolocationPermission.Unavailable);
            }).ConfigureAwait(false);
            try { return await pending.WaitAsync(cancellationToken).ConfigureAwait(false); }
            finally
            {
                await controller.RunGeolocationAsync(_ =>
                {
                    FinishPrompt(GeolocationPermission.Unavailable);
                    return true;
                }).ConfigureAwait(false);
            }
        }
        finally { permissionGate.Release(); }
    }

    protected override async IAsyncEnumerable<GeolocationPosition> WatchCoreAsync(GeolocationOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!await ServicesEnabledAsync(cancellationToken).ConfigureAwait(false)) throw new GeolocationUnavailableException();
        var watch = await controller.RunGeolocationAsync(scene =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsActive(scene)) throw new GeolocationUnavailableException();
            return StartWatch(scene!, options);
        }).ConfigureAwait(false);
        try
        {
            await foreach (var position in watch.Positions.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                if (!watch.Closed) yield return position;
        }
        finally
        {
            await controller.RunGeolocationAsync(_ =>
            {
                FinishWatch(watch);
                return true;
            }).ConfigureAwait(false);
        }
    }

    internal void Stop()
    {
        foreach (var watch in watches) watch.Close(new GeolocationUnavailableException());
        watches.Clear();
        FinishPrompt(GeolocationPermission.Unavailable);
        StopObservingIfIdle();
    }

    private static Task<bool> ServicesEnabledAsync(CancellationToken cancellationToken) =>
        Task.Run(() => CLLocationManager.LocationServicesEnabled, cancellationToken);

    private static bool IsActive(UIWindowScene? scene) => scene?.ActivationState == UISceneActivationState.ForegroundActive;

    private static GeolocationPermission PermissionOf(CLLocationManager manager) =>
        manager.AuthorizationStatus is CLAuthorizationStatus.AuthorizedWhenInUse or CLAuthorizationStatus.AuthorizedAlways
            ? manager.AccuracyAuthorization == CLAccuracyAuthorization.FullAccuracy
                ? GeolocationPermission.Precise : GeolocationPermission.Approximate
            : GeolocationPermission.NotGranted;

    private Task<GeolocationPermission> StartPrompt(UIWindowScene scene)
    {
        var manager = new CLLocationManager();
        if (manager.AuthorizationStatus != CLAuthorizationStatus.NotDetermined)
        {
            using (manager) return Task.FromResult(PermissionOf(manager));
        }
        if (NSBundle.MainBundle.ObjectForInfoDictionary("NSLocationWhenInUseUsageDescription") is not NSString { Length: > 0 })
        {
            manager.Dispose();
            return Task.FromResult(GeolocationPermission.Unavailable);
        }

        Observe(scene);
        var request = prompt = new(manager, new Receiver(this, null));
        try
        {
            manager.Delegate = request.Receiver;
            if (prompt == request) manager.RequestWhenInUseAuthorization();
            return request.Result.Task;
        }
        catch
        {
            FinishPrompt(GeolocationPermission.Unavailable);
            throw;
        }
    }

    private void FinishPrompt(GeolocationPermission permission)
    {
        if (prompt is not { } current) return;
        prompt = null;
        current.Result.TrySetResult(permission);
        current.Manager.Delegate = null!; // Core Location permits detaching the weak Objective-C delegate.
        current.Manager.Dispose();
        current.Receiver.Dispose();
        StopObservingIfIdle();
    }

    private LocationWatch StartWatch(UIWindowScene scene, GeolocationOptions options)
    {
        if (watches.Count >= MaxWatches) throw new GeolocationUnavailableException();
        var manager = new CLLocationManager();
        var permission = PermissionOf(manager);
        if (permission == GeolocationPermission.NotGranted)
        {
            manager.Dispose();
            throw new GeolocationDeniedException();
        }
        Observe(scene);
        var watch = new LocationWatch(this, manager, permission);
        watches.Add(watch);
        try
        {
            manager.DesiredAccuracy = options.EnableHighAccuracy ? CLLocation.AccuracyBest : CLLocation.AccuracyHundredMeters;
            manager.PausesLocationUpdatesAutomatically = false;
            manager.Delegate = watch.Receiver;
            if (watch.Closed) return watch;
            if (options.MaximumAgeMilliseconds > 0 && manager.Location is { } cached)
                LocationsUpdated(watch, [cached]);
            if (!watch.Closed) manager.StartUpdatingLocation();
            return watch;
        }
        catch
        {
            FinishWatch(watch);
            throw;
        }
    }

    private void FinishWatch(LocationWatch watch, Exception? error = null)
    {
        if (!watches.Remove(watch)) return;
        watch.Close(error);
        StopObservingIfIdle();
    }

    private void Observe(UIWindowScene scene)
    {
        if (observedScene?.Handle == scene.Handle) return;
        Stop();
        observedScene = scene;
        backgroundObserver = NSNotificationCenter.DefaultCenter.AddObserver(UIScene.DidEnterBackgroundNotification, _ => Stop(), scene);
    }

    private void StopObservingIfIdle()
    {
        if (watches.Count != 0 || prompt is not null || backgroundObserver is not { } observer) return;
        backgroundObserver = null;
        observedScene = null;
        NSNotificationCenter.DefaultCenter.RemoveObserver(observer);
        observer.Dispose();
    }

    private void AuthorizationChanged(CLLocationManager manager, LocationWatch? watch)
    {
        if (watch is null)
        {
            if (prompt?.Manager == manager && manager.AuthorizationStatus != CLAuthorizationStatus.NotDetermined)
                FinishPrompt(PermissionOf(manager));
            return;
        }
        if (watch.Closed) return;
        var permission = PermissionOf(manager);
        if (permission == GeolocationPermission.NotGranted) FinishWatch(watch, new GeolocationDeniedException());
        else watch.UpdateAuthorization(permission);
    }

    private void LocationsUpdated(LocationWatch watch, CLLocation[] locations)
    {
        if (watch.Closed || !IsActive(observedScene)) return;
        var permission = PermissionOf(watch.Manager);
        if (permission == GeolocationPermission.NotGranted)
        {
            FinishWatch(watch, new GeolocationDeniedException());
            return;
        }
        watch.UpdateAuthorization(permission);
        for (int i = locations.Length - 1; i >= 0; i--)
        {
            if (PositionOf(locations[i]) is not { } position) continue;
            watch.Positions.Writer.TryWrite(position);
            break;
        }
    }

    private void Failed(CLLocationManager manager, CLError code, LocationWatch? watch)
    {
        if (code == CLError.LocationUnknown) return;
        if (watch is not null)
            FinishWatch(watch, code == CLError.Denied ? new GeolocationDeniedException() : new GeolocationUnavailableException());
        else if (prompt?.Manager == manager)
            FinishPrompt(code == CLError.Denied ? GeolocationPermission.NotGranted : GeolocationPermission.Unavailable);
    }

    private static GeolocationPosition? PositionOf(CLLocation location)
    {
        var coordinate = location.Coordinate;
        var accuracy = location.HorizontalAccuracy;
        var timestamp = location.Timestamp.SecondsSince1970 * 1000;
        if (coordinate.Latitude is not (>= -90 and <= 90) || coordinate.Longitude is not (>= -180 and <= 180) ||
            accuracy < 0 || !double.IsFinite(accuracy) || !double.IsFinite(timestamp) ||
            timestamp is < long.MinValue or >= long.MaxValue) return null;

        var vertical = Positive(location.VerticalAccuracy);
        double? altitude = vertical is not null && double.IsFinite(location.Altitude) ? location.Altitude : null;
        double? course = location.Course is >= 0 and < 360 ? location.Course : null;
        return new(coordinate.Latitude, coordinate.Longitude, accuracy, altitude, vertical, course,
            Positive(location.Speed), (long)timestamp);

        static double? Positive(double value) => value >= 0 && double.IsFinite(value) ? value : null;
    }

    private sealed record PermissionPrompt(CLLocationManager Manager, Receiver Receiver)
    {
        internal TaskCompletionSource<GeolocationPermission> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class LocationWatch(IosGeolocation owner, CLLocationManager manager, GeolocationPermission permission)
    {
        private GeolocationPermission permission = permission;
        internal volatile bool Closed;
        internal CLLocationManager Manager { get; } = manager;
        private Receiver? receiver;
        internal Receiver Receiver => receiver ??= new Receiver(owner, this);
        internal Channel<GeolocationPosition> Positions { get; } =
            Channel.CreateBounded<GeolocationPosition>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

        internal void UpdateAuthorization(GeolocationPermission current)
        {
            if (current == permission) return;
            permission = current;
            // Discard any queued position gathered under the previous privacy level.
            Positions.Reader.TryRead(out _);
        }

        internal void Close(Exception? error)
        {
            Closed = true;
            Positions.Writer.TryComplete(error);
            Manager.Delegate = null!; // Core Location permits detaching the weak Objective-C delegate.
            Manager.StopUpdatingLocation();
            Manager.Dispose();
            receiver?.Dispose();
        }
    }

    private sealed class Receiver(IosGeolocation owner, LocationWatch? watch) : CLLocationManagerDelegate
    {
        public override void DidChangeAuthorization(CLLocationManager manager) => owner.AuthorizationChanged(manager, watch);

        public override void LocationsUpdated(CLLocationManager manager, CLLocation[] locations)
        {
            if (watch is not null) owner.LocationsUpdated(watch, locations);
        }

        public override void Failed(CLLocationManager manager, NSError error) => owner.Failed(manager, (CLError)(long)error.Code, watch);
    }
}
