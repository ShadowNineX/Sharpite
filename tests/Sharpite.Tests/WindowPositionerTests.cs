using System.Runtime.InteropServices;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks placement arithmetic independently of a window manager or tray host.</summary>
public sealed class WindowPositionerTests
{
    /// <summary>Window edges align with a work area on a monitor left of the primary display.</summary>
    [Theory]
    [InlineData(WindowAnchor.TopLeft, -1928, 54)]
    [InlineData(WindowAnchor.TopCenter, -1318, 54)]
    [InlineData(WindowAnchor.TopRight, -708, 54)]
    [InlineData(WindowAnchor.LeftCenter, -1928, 296)]
    [InlineData(WindowAnchor.Center, -1318, 296)]
    [InlineData(WindowAnchor.RightCenter, -708, 296)]
    [InlineData(WindowAnchor.BottomLeft, -1928, 538)]
    [InlineData(WindowAnchor.BottomCenter, -1318, 538)]
    [InlineData(WindowAnchor.BottomRight, -708, 538)]
    public void PlacesTheFrameAtWorkAreaAnchors(WindowAnchor anchor, int x, int y)
    {
        var geometry = new PlacementGeometry(new(-1920, 56, 1920, 984), default, 700, 500, -8, -2);
        Assert.Equal((x, y), WindowPositioner.Locate(anchor, geometry, constrain: true));
    }

    /// <summary>The adjacent placement points into the usable area from each edge.</summary>
    [Theory]
    [InlineData(460, 0, 380, 30)]
    [InlineData(460, 770, 380, 610)]
    [InlineData(10, 390, 40, 325)]
    [InlineData(960, 390, 770, 325)]
    public void PlacesTrayWindowsOnTheInwardSide(int iconX, int iconY, int x, int y)
    {
        var geometry = new PlacementGeometry(new(40, 30, 920, 740), new(iconX, iconY, 30, 30), 190, 160, 0, 0);
        Assert.Equal((x, y), WindowPositioner.Locate(WindowAnchor.Tray, geometry, constrain: false));
    }

    /// <summary>Each explicit tray anchor uses the requested edge and vertical side.</summary>
    [Theory]
    [InlineData(WindowAnchor.TrayLeft, 450, 240)]
    [InlineData(WindowAnchor.TrayCenter, 365, 240)]
    [InlineData(WindowAnchor.TrayRight, 480, 240)]
    [InlineData(WindowAnchor.TrayBottomLeft, 450, 430)]
    [InlineData(WindowAnchor.TrayBottomCenter, 365, 430)]
    [InlineData(WindowAnchor.TrayBottomRight, 480, 430)]
    public void PlacesTrayWindowsAtExplicitAnchors(WindowAnchor anchor, int x, int y)
    {
        var geometry = new PlacementGeometry(new(0, 0, 1000, 800), new(450, 400, 30, 30), 200, 160, 0, 0);
        Assert.Equal((x, y), WindowPositioner.Locate(anchor, geometry, constrain: false));
    }

    /// <summary>Clamping preserves the requested size and keeps the frame as visible as possible.</summary>
    [Fact]
    public void ConstrainsOverflowAndCanOptOut()
    {
        var geometry = new PlacementGeometry(new(0, 0, 1000, 760), new(970, 760, 20, 40), 200, 300, 0, 0);
        Assert.Equal((880, 460), WindowPositioner.Locate(WindowAnchor.TrayCenter, geometry, constrain: false));
        Assert.Equal((800, 460), WindowPositioner.Locate(WindowAnchor.TrayCenter, geometry, constrain: true));
        Assert.Equal((0, 0), WindowPositioner.Locate(WindowAnchor.BottomRight, geometry with { Width = 1200, Height = 900 }, constrain: true));
    }

    /// <summary>The caller-owned native geometry consists of twelve 32-bit integers.</summary>
    [Fact]
    public void InteropGeometryHasTheExpectedLayout()
    {
        Assert.Equal(16, Marshal.SizeOf<PlacementRect>());
        Assert.Equal(48, Marshal.SizeOf<PlacementGeometry>());
    }
}
