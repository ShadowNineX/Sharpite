using Sharpite;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Validates activation frames, URI selection and single-instance ownership.</summary>
public sealed class ActivationTests
{
    /// <summary>Checks frame limits and UTF-8 argument round trips.</summary>
    [Fact]
    public void CodecBoundsAndRejectsMalformedFrames()
    {
        string[] args = ["hello world", "myapp://open/a", "å"];
        Assert.Equal(args, ActivationEndpoint.Decode(ActivationEndpoint.Encode(args)));
        Assert.Throws<ArgumentException>(() => ActivationEndpoint.Encode(new string[129]));
        Assert.Throws<ArgumentException>(() => ActivationEndpoint.Encode([new string('x', 65536)]));
        Assert.Throws<ArgumentException>(() => ActivationEndpoint.Decode([1, 0, 0, 0, 255, 255, 255, 127]));
    }

    /// <summary>Concurrent launches deliver each invocation to the same primary.</summary>
    [Fact]
    public async Task ConcurrentLaunchesReachOnePrimary()
    {
        var appId = "activation-test-" + Guid.NewGuid().ToString("N");
        var received = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var primary = ActivationEndpoint.Start(appId, a => { received.Add(a[0]); return true; }, [], out bool first);
        Assert.True(first);
        // Real processes have independent main threads. Keep blocking launches
        // off the primary's thread pool so it can service I/O on two-core hosts.
        const int launches = 40;
        await Task.WhenAll(Enumerable.Range(0, launches).Select(i => Task.Factory.StartNew(() =>
        {
            using var secondary = ActivationEndpoint.Start(appId, _ => true, [i.ToString()], out bool isPrimary);
            Assert.False(isPrimary);
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        Assert.Equal(launches, received.Count);
        Assert.Equal(launches, received.Distinct().Count());
    }

    /// <summary>Only valid protocols are included in packaging declarations.</summary>
    [Fact]
    public void SchemesAndManifestAreValidated()
    {
        var builder = SharpiteApp.CreateBuilder().DeepLink("myapp");
        Assert.Contains("myapp", builder.DeepLinkSchemes);
        Assert.Throws<ArgumentException>(() => builder.DeepLink("bad:scheme"));
        Assert.Equal("<uap10:Extension Category=\"windows.protocol\"><uap10:Protocol Name=\"myapp\" Parameters=\"&quot;%1&quot;\" /></uap10:Extension>",
            DeepLinkManifest.Windows("MyApp"));
        Assert.Contains(new string('s', 2048), DeepLinkManifest.Windows(new string('s', 2048)));
        Assert.Throws<ArgumentOutOfRangeException>(() => DeepLinkManifest.Windows("a"));
        Assert.Throws<ArgumentOutOfRangeException>(() => DeepLinkManifest.Windows(new string('s', 2049)));
        Assert.Contains("x-scheme-handler/myapp", DeepLinkManifest.Linux("myapp", "/opt/my app"));
        Assert.Contains("CFBundleURLSchemes", DeepLinkManifest.MacOS("myapp"));
    }
    /// <summary>Selects registered schemes from bounded cold-start URL events.</summary>
    [Fact]
    public void ColdOpenUrlsAreRecognizedAndBounded()
    {
        using var app = SharpiteApp.CreateBuilder(["myapp://argument"]).DeepLink("myapp").Build();
        app.HandleEvent(0, 21, "other://ignored", "");
        app.HandleEvent(0, 21, "myapp://finder", "");
        Assert.Equal(new[] { "myapp://argument", "myapp://finder" }, app.GetInitialDeepLinks());
        for (int i = 0; i < 140; i++) app.HandleEvent(0, 21, $"myapp://item/{i}", "");
        Assert.Equal(129, app.GetInitialDeepLinks().Length);
    }
}
