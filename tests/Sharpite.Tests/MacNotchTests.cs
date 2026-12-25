using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks opt-in notch configuration before native creation.</summary>
public sealed class MacNotchTests
{
    /// <summary>Notch dimensions describe the inner webview and preserve the requested settings.</summary>
    [Fact]
    public void ConfiguresOwnedGeometryAndRejectsInvalidSettings()
    {
        var options = new WindowOptions("notch");
        var notch = new MacNotchOptions { Width = 400, Height = 100, Animated = true, DisplayId = 42 };
        Assert.Same(options, options.MacNotch(notch));
        Assert.Equal(460, options.Width);
        Assert.Equal(112, options.Height);
        Assert.True(options.Transparent);
        Assert.True(options.Frameless);
        Assert.Same(notch, options.Notch);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MacNotch(new() { Width = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MacNotch(new() { Height = 32701 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MacNotch(new() { DisplayId = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MacNotch(new() { AnimationDuration = TimeSpan.Zero }));
        Assert.Same(notch, options.Notch);
    }
}
