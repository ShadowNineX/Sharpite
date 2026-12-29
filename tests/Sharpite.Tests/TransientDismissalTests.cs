using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks that transient window dismissal remains an independent startup choice.</summary>
public sealed class TransientDismissalTests
{
    /// <summary>Ordinary windows and reconfigured windows retain independent policies.</summary>
    [Fact]
    public void FocusAndEscapeSettingsCanBeCombinedAndClearedIndependently()
    {
        var standard = new WindowOptions("default");
        var transient = new WindowOptions("transient");
        Assert.Same(transient, transient.HideOnFocusLost());
        Assert.Equal(TransientDismissal.FocusLost, transient.Dismissal);
        Assert.Same(transient, transient.HideOnEscape());
        Assert.Equal(TransientDismissal.FocusLost | TransientDismissal.Escape, transient.Dismissal);
        transient.HideOnFocusLost(false);
        Assert.Equal(TransientDismissal.Escape, transient.Dismissal);
        transient.HideOnEscape(false);
        Assert.Equal(TransientDismissal.None, transient.Dismissal);
        Assert.Equal(TransientDismissal.None, standard.Dismissal);
    }

    /// <summary>Each window snapshots the options and rejects Escape dismissal on Chromium.</summary>
    [Fact]
    public async Task ConfiguredEscapePolicyIsSnapshotted()
    {
        await using var app = SharpiteApp.CreateBuilder().UseBackend(WebViewBackend.Chromium).Build();
        var options = new WindowOptions("transient").HideOnEscape();
        var window = new Window(app, 1, options, null, null);
        options.HideOnEscape(false);
        Assert.Throws<PlatformNotSupportedException>(() => window.CreateShell());
    }
}
