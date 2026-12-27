using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks opt-in macOS inactive webview scheduling configuration.</summary>
public sealed class MacInactiveSchedulingTests
{
    /// <summary>Policies are validated, scoped to a window and resettable to the engine default.</summary>
    [Fact]
    public void PoliciesArePerWindowAndValidated()
    {
        var first = new WindowOptions("first");
        var second = new WindowOptions("second");
        Assert.Null(first.MacInactiveScheduling);
        foreach (var policy in Enum.GetValues<MacInactiveSchedulingPolicy>())
        {
            Assert.Same(first, first.UseMacInactiveSchedulingPolicy(policy));
            Assert.Equal(policy, first.MacInactiveScheduling);
            Assert.Null(second.MacInactiveScheduling);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => first.UseMacInactiveSchedulingPolicy((MacInactiveSchedulingPolicy)99));
        Assert.Equal(MacInactiveSchedulingPolicy.None, first.MacInactiveScheduling);
        Assert.Same(first, first.UseMacInactiveSchedulingPolicy(null));
        Assert.Null(first.MacInactiveScheduling);
    }

    /// <summary>The opt-in is rejected before creating a window on unsupported systems.</summary>
    [Fact]
    public void InactiveSchedulingRequiresMacOS14()
    {
        if (OperatingSystem.IsMacOSVersionAtLeast(14)) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("test")
            .UseMacInactiveSchedulingPolicy(MacInactiveSchedulingPolicy.Throttle), null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>The policy is snapshotted and rejected by the Chromium backend.</summary>
    [Fact]
    public void InactiveSchedulingRequiresTheSystemWebview()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("test").UseMacInactiveSchedulingPolicy(MacInactiveSchedulingPolicy.None);
        var window = new Window(app, 1, options, null, null);
        options.UseMacInactiveSchedulingPolicy(null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
