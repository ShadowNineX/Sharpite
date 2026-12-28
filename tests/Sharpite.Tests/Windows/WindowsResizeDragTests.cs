using Windows.Win32;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks Win32 sizing request parameters without injecting desktop input.</summary>
public sealed class WindowsResizeDragTests
{
    /// <summary>Each edge and corner selects the matching Windows sizing operation.</summary>
    [Fact]
    public void MapsOnlyTheEightSizingDirections()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        uint[] expected =
        [
            0, PInvoke.HTLEFT, PInvoke.HTRIGHT, 0,
            PInvoke.HTTOP, PInvoke.HTTOPLEFT, PInvoke.HTTOPRIGHT, 0,
            PInvoke.HTBOTTOM, PInvoke.HTBOTTOMLEFT, PInvoke.HTBOTTOMRIGHT, 0,
            0, 0, 0, 0
        ];
        for (int value = 0; value < expected.Length; value++)
            Assert.Equal(expected[value], WindowsResizeDrag.HitTest(value));
        Assert.Equal(0u, WindowsResizeDrag.HitTest(-1));
        Assert.Equal(0u, WindowsResizeDrag.HitTest(17));
        Assert.False(WindowsResizeDrag.TryStart(-1, 1));
    }

    /// <summary>Screen coordinates use signed fields and reject points outside the message's range.</summary>
    [Fact]
    public void PacksSignedScreenCoordinatesWithoutWrapping()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        Assert.True(WindowsResizeDrag.TryPackScreenPoint(short.MinValue, short.MaxValue, out var opposite));
        Assert.Equal(0x7fff8000u, unchecked((uint)(nint)opposite));
        Assert.True(WindowsResizeDrag.TryPackScreenPoint(42, -2, out var negative));
        Assert.Equal(0xfffe002au, unchecked((uint)(nint)negative));
        Assert.False(WindowsResizeDrag.TryPackScreenPoint(short.MinValue - 1, 0, out _));
        Assert.False(WindowsResizeDrag.TryPackScreenPoint(0, short.MaxValue + 1, out _));
    }
}
