using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks that pre-existing asset and origin policies cannot be bypassed by loopback mode.</summary>
public sealed class LocalhostTests
{
    /// <summary>Invalid combinations fail before server or middleware initialization.</summary>
    [Fact]
    public void LoopbackRejectsIncompatibleDesktopOptions()
    {
        var remote = SharpiteApp.CreateBuilder([]).MainWindow(w => w.Navigate("https://example.org/"));
        remote.LocalhostFactory = _ => throw new NotSupportedException();
        Assert.Throws<InvalidOperationException>(remote.Build);
        var assets = SharpiteApp.CreateBuilder([]).UseAssetMiddleware(_ => throw new NotSupportedException());
        assets.LocalhostFactory = _ => throw new NotSupportedException();
        Assert.Throws<InvalidOperationException>(assets.Build);
    }

    /// <summary>A regular desktop app still uses the original asset origin and profile.</summary>
    [Fact]
    public void OrdinaryDesktopBuildHasNoLoopbackListener()
    {
        using var app = SharpiteApp.CreateBuilder([]).Build();
        var window = new Window(app, 1, new WindowOptions("main"), null, null);
        Assert.Null(app.LocalhostOrigin);
        Assert.Equal("", window.ProfileKey);
        Assert.False(window.CanNavigate("http://127.0.0.1:8080/"));
    }
}
