using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks opt-in macOS first-click configuration.</summary>
public sealed class MacFirstMouseTests
{
    /// <summary>The opt-in is scoped to one window and can be removed before construction.</summary>
    [Fact]
    public void FirstMouseIsPerWindowAndDefaultsToNativeBehavior()
    {
        var first = new WindowOptions("first");
        var second = new WindowOptions("second");
        Assert.False(first.MacAcceptFirstMouse);
        Assert.Same(first, first.AcceptMacFirstMouse());
        Assert.True(first.MacAcceptFirstMouse);
        Assert.False(second.MacAcceptFirstMouse);
        Assert.Same(first, first.AcceptMacFirstMouse(false));
        Assert.False(first.MacAcceptFirstMouse);
    }

    /// <summary>First-click opt-in is rejected before creating a non-macOS system window.</summary>
    [Fact]
    public void FirstMouseRequiresMacOS()
    {
        if (OperatingSystem.IsMacOS()) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("test").AcceptMacFirstMouse(), null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>The option is snapshotted and rejected by the Chromium backend.</summary>
    [Fact]
    public void FirstMouseRequiresTheSystemWebview()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("test").AcceptMacFirstMouse();
        var window = new Window(app, 1, options, null, null);
        options.AcceptMacFirstMouse(false);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
