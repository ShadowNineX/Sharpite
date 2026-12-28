using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks point selection independently of monitor hardware and compositor layout.</summary>
public sealed class DisplayAtTests
{
    /// <summary>Includes top and left edges, excludes bottom and right edges, and accepts a negative origin.</summary>
    [Fact]
    public void AdjacentDisplaysUseHalfOpenBounds()
    {
        var left = Display("Left", new(-200, -50, 200, 150));
        var right = Display("Right", new(0, -50, 200, 150), isPrimary: true);
        DisplayInfo[] displays = [left, right];

        Assert.Same(left, Window.SelectDisplayAt(displays, -200, -50));
        Assert.Same(left, Window.SelectDisplayAt(displays, -1, 99));
        Assert.Same(right, Window.SelectDisplayAt(displays, 0, 99));
        Assert.Null(Window.SelectDisplayAt(displays, 200, 99));
        Assert.Null(Window.SelectDisplayAt(displays, 0, 100));
        Assert.Null(Window.SelectDisplayAt([], 0, 0));
    }

    /// <summary>Prefers primary, then current, then a consistent order for otherwise tied outputs.</summary>
    [Fact]
    public void OverlapsHaveDeterministicSelection()
    {
        DesktopRect bounds = new(-100, -100, 200, 200);
        var unnamed = Display("", bounds);
        var alpha = Display("Alpha", bounds);
        var beta = Display("Beta", bounds);
        var current = beta with { IsCurrent = true };
        var primary = alpha with { IsPrimary = true };

        Assert.Same(primary, Window.SelectDisplayAt([current, unnamed, primary], 0, 0));
        Assert.Same(current, Window.SelectDisplayAt([unnamed, alpha, current], 0, 0));
        Assert.Same(alpha, Window.SelectDisplayAt([beta, alpha], 0, 0));
        Assert.Same(alpha, Window.SelectDisplayAt([alpha, beta], 0, 0));
    }

    /// <summary>Computes rectangle endpoints outside the coordinate type without overflow.</summary>
    [Fact]
    public void LargeRectanglesUseWidenedEndpoints()
    {
        var high = Display("High", new(int.MaxValue - 10, int.MaxValue - 10, 20, 20));
        var invalid = Display("Invalid", new(int.MinValue, int.MinValue, int.MinValue, 20), isPrimary: true);

        Assert.Same(high, Window.SelectDisplayAt([high], int.MaxValue, int.MaxValue));
        Assert.Null(Window.SelectDisplayAt([high, invalid], int.MinValue, int.MinValue));
    }

    private static DisplayInfo Display(string name, DesktopRect bounds, bool isPrimary = false) =>
        new(name, bounds, bounds, 100, isPrimary, IsCurrent: false);
}
