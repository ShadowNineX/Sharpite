using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the opt-in and platform bounds of the AppKit Escape policy.</summary>
public sealed class MacFullscreenEscapeTests
{
    /// <summary>The native policy defaults off and is captured when the window is constructed.</summary>
    [Fact]
    public void FullscreenEscapePolicyIsOptInAndSnapshotted()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test");
        var ordinary = new Window(app, 1, options, null, null);
        Assert.False(ordinary.MacFullscreenEscapeExitPrevented);
        Assert.Same(options, options.PreventMacEscapeFromExitingFullscreen());
        var selected = new Window(app, 2, options, null, null);
        Assert.True(selected.MacFullscreenEscapeExitPrevented);
        Assert.Same(options, options.PreventMacEscapeFromExitingFullscreen(false));
        Assert.False(new Window(app, 3, options, null, null).MacFullscreenEscapeExitPrevented);
        Assert.False(ordinary.MacFullscreenEscapeExitPrevented);
        Assert.True(selected.MacFullscreenEscapeExitPrevented);
    }

    /// <summary>The system backend outside macOS cannot apply the native policy.</summary>
    [Fact]
    public void OptInRequiresMacOS()
    {
        if (OperatingSystem.IsMacOS()) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("test").PreventMacEscapeFromExitingFullscreen();
        var window = new Window(app, 1, options, null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>The Chromium backend cannot apply the native policy.</summary>
    [Fact]
    public void OptInRequiresSystemBackend()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("test").PreventMacEscapeFromExitingFullscreen();
        var window = new Window(app, 1, options, null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
