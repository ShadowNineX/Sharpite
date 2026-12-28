using Xunit;

namespace Sharpite.Tests;

/// <summary>Validates macOS positioning requests before entering AppKit.</summary>
public sealed class MacTrafficLightTests
{
    /// <summary>Placement is optional and can be reset independently of an explicit title-bar style.</summary>
    [Fact]
    public void PositionIsIndependentOfAnExplicitTitleBarStyle()
    {
        var options = new WindowOptions("window").UseMacTitleBarStyle(MacTitleBarStyle.Overlay, hideTitle: true);
        Assert.Null(options.MacTrafficLights);
        var position = new MacTrafficLightPosition(24.5, 56);
        Assert.Same(options, options.UseMacTrafficLightPosition(position));
        Assert.Equal(position, options.MacTrafficLights);
        Assert.Equal(MacTitleBarStyle.Overlay, options.MacTitleBar?.Style);
        options.UseMacTrafficLightPosition(null);
        Assert.Null(options.MacTrafficLights);
        Assert.True(options.MacTitleBar?.HideTitle);
    }

    /// <summary>Rejects coordinates AppKit cannot use before changing the requested position.</summary>
    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.PositiveInfinity)]
    public void RejectsInvalidCoordinates(double x, double y)
    {
        var retained = new MacTrafficLightPosition(10, 48);
        var options = new WindowOptions("window").UseMacTrafficLightPosition(retained);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.UseMacTrafficLightPosition(new MacTrafficLightPosition(x, y)));
        Assert.Equal(retained, options.MacTrafficLights);
    }
}
