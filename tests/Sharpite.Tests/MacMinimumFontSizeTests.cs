using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks per-window WKWebView minimum font size configuration.</summary>
public sealed class MacMinimumFontSizeTests
{
    /// <summary>Fractional points, explicit zero and the WebKit default are distinct options per window.</summary>
    [Fact]
    public void MinimumFontSizePreservesPerWindowValues()
    {
        var target = new WindowOptions("target");
        var peer = new WindowOptions("peer");
        Assert.Null(target.MacMinimumFontSize);
        Assert.Same(target, target.UseMacWebViewMinimumFontSize(17.5));
        Assert.Equal(17.5, target.MacMinimumFontSize);
        Assert.Null(peer.MacMinimumFontSize);
        Assert.Same(target, target.UseMacWebViewMinimumFontSize(0));
        Assert.Equal(0.0, target.MacMinimumFontSize);
        Assert.Same(target, target.UseMacWebViewMinimumFontSize(null));
        Assert.Null(target.MacMinimumFontSize);
    }

    /// <summary>Invalid point values are rejected before changing the options.</summary>
    [Theory]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    public void MinimumFontSizeRejectsInvalidPoints(double points)
    {
        var options = new WindowOptions("test").UseMacWebViewMinimumFontSize(17.5);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.UseMacWebViewMinimumFontSize(points));
        Assert.Equal(17.5, options.MacMinimumFontSize);
    }

    /// <summary>An explicit zero requires macOS even though WebKit's default is zero.</summary>
    [Fact]
    public void ExplicitMinimumFontSizeRequiresMacOS()
    {
        if (OperatingSystem.IsMacOS()) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test").UseMacWebViewMinimumFontSize(0);
        var window = new Window(app, 1, options, null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>The selected setting is snapshotted and Chromium does not implement it.</summary>
    [Fact]
    public void MinimumFontSizeRequiresTheSystemWebview()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("test").UseMacWebViewMinimumFontSize(17.5);
        var window = new Window(app, 1, options, null, null);
        options.UseMacWebViewMinimumFontSize(null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
