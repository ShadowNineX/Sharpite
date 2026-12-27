using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks per-window browser download configuration.</summary>
public sealed class BrowserDownloadPolicyTests
{
    /// <summary>The cross-platform option does not change the selected profile or another window.</summary>
    [Fact]
    public async Task BrowserDownloadPolicyIsPerWindow()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var standard = new WindowOptions("standard").Profile("shared");
        var blocked = new WindowOptions("blocked").Profile("shared");
        Assert.Same(blocked, blocked.DisableBrowserDownloads());
        Assert.True(blocked.BrowserDownloadsDisabled);
        Assert.False(standard.BrowserDownloadsDisabled);
        Assert.Equal(new Window(app, 1, standard, null, null).ProfileKey,
            new Window(app, 2, blocked, null, null).ProfileKey);
        Assert.Same(blocked, blocked.DisableBrowserDownloads(false));
        Assert.False(blocked.BrowserDownloadsDisabled);
    }

    /// <summary>Capture the option when creating the window and disallow unsupported backends.</summary>
    [Fact]
    public async Task BrowserDownloadBlockingRequiresSupportedSystemWebview()
    {
        await using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("blocked").DisableBrowserDownloads();
        var window = new Window(app, 1, options, null, null);
        options.DisableBrowserDownloads(false);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
