using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks per-window WKWebView swipe navigation configuration.</summary>
public sealed class MacSwipeNavigationTests
{
    /// <summary>Explicit settings are independent per option and null follows WebKit's default.</summary>
    [Fact]
    public void SwipeNavigationCanBeExplicitOrFollowTheNativeDefault()
    {
        var target = new WindowOptions("target").AllowMacMagnification(false);
        var peer = new WindowOptions("peer");
        Assert.Null(target.MacSwipeNavigation);
        Assert.Same(target, target.AllowMacSwipeNavigation());
        Assert.True(target.MacSwipeNavigation);
        Assert.False(target.MacMagnification);
        Assert.Null(peer.MacSwipeNavigation);
        Assert.Same(target, target.AllowMacSwipeNavigation(false));
        Assert.False(target.MacSwipeNavigation);
        Assert.Same(target, target.AllowMacSwipeNavigation(null));
        Assert.Null(target.MacSwipeNavigation);
    }

    /// <summary>Even an explicitly disabled setting requires macOS.</summary>
    [Fact]
    public void ExplicitSwipeNavigationRequiresMacOS()
    {
        if (OperatingSystem.IsMacOS()) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("test").AllowMacSwipeNavigation(false), null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>The selected setting is snapshotted and Chromium does not implement it.</summary>
    [Fact]
    public void SwipeNavigationRequiresTheSystemWebview()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("test").AllowMacSwipeNavigation();
        var window = new Window(app, 1, options, null, null);
        options.AllowMacSwipeNavigation(null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
