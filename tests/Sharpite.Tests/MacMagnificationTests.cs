using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks per-window WKWebView magnification configuration.</summary>
public sealed class MacMagnificationTests
{
    /// <summary>Both explicit values are available and a cleared setting retains the native default.</summary>
    [Fact]
    public void MagnificationIsPerWindowAndCanFollowTheNativeDefault()
    {
        var target = new WindowOptions("target");
        var peer = new WindowOptions("peer");
        Assert.Null(target.MacMagnification);
        Assert.Same(target, target.AllowMacMagnification());
        Assert.True(target.MacMagnification);
        Assert.Null(peer.MacMagnification);
        Assert.Same(target, target.AllowMacMagnification(false));
        Assert.False(target.MacMagnification);
        Assert.Same(target, target.AllowMacMagnification(null));
        Assert.Null(target.MacMagnification);
    }

    /// <summary>An explicit disabled setting cannot silently pass through the non-Mac system backend.</summary>
    [Fact]
    public void ExplicitMagnificationRequiresMacOS()
    {
        if (OperatingSystem.IsMacOS()) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("test").AllowMacMagnification(false), null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>The selected setting is snapshotted and Chromium does not implement it.</summary>
    [Fact]
    public void MagnificationRequiresTheSystemWebview()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("test").AllowMacMagnification();
        var window = new Window(app, 1, options, null, null);
        options.AllowMacMagnification(null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
