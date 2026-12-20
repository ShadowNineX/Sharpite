using System.Runtime.CompilerServices;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the shared location policy without requesting device permissions or coordinates.</summary>
public sealed class MobileGeolocationTests
{
    /// <summary>A one-shot grant skips stale or invalid readings without prompting or granting a watch.</summary>
    [Fact]
    public async Task SingleReadUsesTheFirstAcceptableFixAndReleasesItsProvider()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var fresh = new GeolocationPosition(35, -102, 9, null, null, null, null, now);
        var service = new Probe(GeolocationAccess.Read, [
            fresh with { Latitude = 27, Timestamp = now - 60_000 },
            fresh with { Longitude = 181 },
            fresh
        ]);
        var result = await service.GetCurrentPositionAsync(new() { MaximumAgeMilliseconds = 10_000 }, cancellation);
        Assert.Equal(fresh, result);
        Assert.True(service.Stopped);
        Assert.Equal(0, service.PermissionRequests);
        Assert.Throws<GeolocationDeniedException>(() => service.WatchPositionAsync(null, cancellation));
        await Assert.ThrowsAsync<GeolocationDeniedException>(() => service.RequestPermissionsAsync(false, cancellation));
    }

    /// <summary>A watch has an independent grant and ends its provider subscription when disposed.</summary>
    [Fact]
    public async Task WatchDisposalReleasesTheProvider()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var fix = new GeolocationPosition(51, 0, 4, 10, null, null, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var service = new Probe(GeolocationAccess.Watch, [fix]);
        await Assert.ThrowsAsync<GeolocationDeniedException>(() => service.GetCurrentPositionAsync(null, cancellation));
        await using (var watch = service.WatchPositionAsync(new() { MaximumAgeMilliseconds = 1000 }, cancellation)
            .GetAsyncEnumerator(cancellation))
        {
            Assert.True(await watch.MoveNextAsync());
            Assert.Equal(fix, watch.Current);
            Assert.False(service.Stopped);
        }
        Assert.True(service.Stopped);
    }

    /// <summary>A native timeout interrupts a pending provider and reports the declared location error.</summary>
    [Fact]
    public async Task MissingFixTimesOutAndReleasesTheProvider()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var service = new Probe(GeolocationAccess.Read, []);
        await Assert.ThrowsAsync<GeolocationTimeoutException>(() =>
            service.GetCurrentPositionAsync(new() { TimeoutMilliseconds = 30 }, cancellation));
        Assert.True(service.Stopped);
    }

    /// <summary>Permission inspection does not grant permission requests or reads.</summary>
    [Fact]
    public async Task CheckingPermissionIsIndependentOfRequestingAccess()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var service = new Probe(GeolocationAccess.CheckPermission, []);
        Assert.Equal(GeolocationPermission.NotGranted, await service.CheckPermissionsAsync(cancellation));
        await Assert.ThrowsAsync<GeolocationDeniedException>(() => service.RequestPermissionsAsync(true, cancellation));
        await Assert.ThrowsAsync<GeolocationDeniedException>(() => service.GetCurrentPositionAsync(null, cancellation));
        Assert.Equal(0, service.PermissionRequests);
    }

    private sealed class Probe(GeolocationAccess access, GeolocationPosition[] readings) : MobileGeolocation(access)
    {
        internal int PermissionRequests { get; private set; }
        internal bool Stopped { get; private set; }

        protected override Task<GeolocationPermission> CheckPermissionsCoreAsync(CancellationToken cancellationToken) =>
            Task.FromResult(GeolocationPermission.NotGranted);

        protected override Task<GeolocationPermission> RequestPermissionsCoreAsync(bool precise, CancellationToken cancellationToken)
        {
            PermissionRequests++;
            return Task.FromResult(GeolocationPermission.NotGranted);
        }

        protected override async IAsyncEnumerable<GeolocationPosition> WatchCoreAsync(GeolocationOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            try
            {
                foreach (var reading in readings) yield return reading;
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally { Stopped = true; }
        }
    }
}
