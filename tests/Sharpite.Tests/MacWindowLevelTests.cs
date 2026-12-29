using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks named AppKit startup level configuration and precedence.</summary>
public sealed class MacWindowLevelTests
{
    /// <summary>A named level takes precedence over startup topmost and is snapshotted for the window.</summary>
    [Fact]
    public void ExplicitLevelOverridesStartupTopmost()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test").AlwaysOnTop();
        var ordinary = new Window(app, 1, options, null, null);
        Assert.True(ordinary.ShouldApplyStartupTopmost);
        Assert.Same(options, options.UseMacWindowLevel(MacWindowLevel.Normal));
        var selected = new Window(app, 2, options, null, null);
        Assert.True(ordinary.ShouldApplyStartupTopmost);
        Assert.False(selected.ShouldApplyStartupTopmost);
        Assert.Same(options, options.UseMacWindowLevel(null));
        Assert.False(selected.ShouldApplyStartupTopmost);
        var peer = new Window(app, 3, options, null, null);
        Assert.True(peer.ShouldApplyStartupTopmost);
    }

    /// <summary>Every public named level is accepted and invalid enum values preserve the previous setting.</summary>
    [Fact]
    public void WindowLevelsRejectUnknownValues()
    {
        var options = new WindowOptions("test");
        foreach (var level in Enum.GetValues<MacWindowLevel>())
        {
            Assert.Same(options, options.UseMacWindowLevel(level));
            Assert.Equal(level, options.ConfiguredMacWindowLevel);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => options.UseMacWindowLevel((MacWindowLevel)8));
        Assert.Equal(MacWindowLevel.ScreenSaver, options.ConfiguredMacWindowLevel);
    }

    /// <summary>An explicit macOS window level cannot silently pass through the non-Mac system backend.</summary>
    [Fact]
    public void ExplicitWindowLevelRequiresMacOS()
    {
        if (OperatingSystem.IsMacOS()) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test").UseMacWindowLevel(MacWindowLevel.Normal);
        var window = new Window(app, 1, options, null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>An explicit window level requires the system webview backend.</summary>
    [Fact]
    public void WindowLevelRequiresTheSystemWebview()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("test").UseMacWindowLevel(MacWindowLevel.Floating);
        var window = new Window(app, 1, options, null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
