using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks opt-in macOS link preview configuration.</summary>
public sealed class MacLinkPreviewTests
{
    /// <summary>The option is independent per window and can be restored to the default.</summary>
    [Fact]
    public void LinkPreviewsAreEnabledByDefaultAndOptOutIsScoped()
    {
        var first = new WindowOptions("first");
        var second = new WindowOptions("second");
        Assert.False(first.MacLinkPreviewsDisabled);
        Assert.Same(first, first.DisableMacLinkPreviews());
        Assert.True(first.MacLinkPreviewsDisabled);
        Assert.False(second.MacLinkPreviewsDisabled);
        Assert.Same(first, first.DisableMacLinkPreviews(false));
        Assert.False(first.MacLinkPreviewsDisabled);
    }

    /// <summary>Enabling the option fails before creation on other operating systems.</summary>
    [Fact]
    public void UnsupportedSystemRejectsLinkPreviewOptOut()
    {
        if (OperatingSystem.IsMacOS()) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("test").DisableMacLinkPreviews(), null, null);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }

    /// <summary>Chromium does not accept a WKWebView-only option even on macOS.</summary>
    [Fact]
    public void ChromiumRejectsLinkPreviewOptOut()
    {
        using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("test").DisableMacLinkPreviews();
        var window = new Window(app, 1, options, null, null);
        options.DisableMacLinkPreviews(false);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
