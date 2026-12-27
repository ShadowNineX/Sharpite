using System.Runtime.Versioning;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the Windows fullscreen transition with simulated native effects.</summary>
public sealed class WindowsFullscreenTests
{
    private static readonly RECT Left = new() { left = -2560, top = -144, right = 0, bottom = 1296 };
    private static readonly RECT Right = new() { left = 0, top = 0, right = 1920, bottom = 1080 };

    /// <summary>Uses half-open physical bounds and rejects empty or overflowing monitor sizes.</summary>
    [Fact]
    public void PhysicalMonitorBoundsAllowNegativeOriginsAndRejectOverflow()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        Assert.True(WindowsFrame.ContainsFullscreenPoint(Left, -2560, -144));
        Assert.True(WindowsFrame.ContainsFullscreenPoint(Left, -1, 1295));
        Assert.False(WindowsFrame.ContainsFullscreenPoint(Left, 0, 0));
        Assert.False(WindowsFrame.ContainsFullscreenPoint(Left, -1, 1296));
        Assert.True(WindowsFrame.ContainsFullscreenPoint(Right, 0, 0));
        Assert.True(WindowsFrame.TryFullscreenSize(Left, out int width, out int height));
        Assert.Equal((2560, 1440), (width, height));
        Assert.False(WindowsFrame.TryFullscreenSize(default, out _, out _));
        Assert.False(WindowsFrame.TryFullscreenSize(
            new() { left = int.MinValue, right = int.MaxValue, bottom = 20 }, out _, out _));
    }

    /// <summary>Retargeting, including a no-op on the same monitor, keeps the first restore point.</summary>
    [Fact]
    public void RetargetRestoresTheOriginalWindowedFrame()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture();
        Assert.True(fixture.Change(Left));
        Assert.True(fixture.Frame.Fullscreen);
        Assert.Equal(Left, fixture.Current.Bounds);
        Assert.True(fixture.Change(Left));
        Assert.Equal(1, fixture.ApplyCount);
        Assert.True(fixture.Change(Right));
        Assert.Equal(Right, fixture.Current.Bounds);
        Assert.Equal(2, fixture.ApplyCount);
        Assert.Empty(fixture.Restores);

        Assert.True(fixture.Change(null));
        Assert.False(fixture.Frame.Fullscreen);
        fixture.AssertOriginal(Assert.Single(fixture.Restores));
    }

    /// <summary>Failed moves and failed exits leave the original placement available for retry.</summary>
    [Fact]
    public void FailedTransitionsPreserveTheOriginalRestorePoint()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = new Fixture();
        Assert.True(fixture.Change(Left));

        fixture.FailApply = true;
        Assert.False(fixture.Change(Right));
        Assert.True(fixture.Frame.Fullscreen);
        Assert.Equal(Left, fixture.Current.Bounds);

        fixture.FailNextRestore = true;
        Assert.False(fixture.Change(null));
        Assert.True(fixture.Frame.Fullscreen);
        Assert.Equal(Left, fixture.Current.Bounds);
        fixture.AssertOriginal(fixture.Restores[^2]);

        Assert.True(fixture.Change(null));
        Assert.False(fixture.Frame.Fullscreen);
        fixture.AssertOriginal(fixture.Restores[^1]);
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private sealed class Fixture
    {
        private const int NormalStyle = 0x16cf0000;
        private static readonly RECT NormalBounds = new() { left = 37, top = 43, right = 755, bottom = 619 };
        private static readonly WINDOWPLACEMENT Original = new()
        {
            showCmd = SHOW_WINDOW_CMD.SW_SHOWMAXIMIZED,
            rcNormalPosition = NormalBounds
        };

        internal readonly WindowsFrame Frame = new(1, false, false, TitleBarTheme.System);
        internal readonly List<(int Style, WINDOWPLACEMENT Placement)> Restores = [];
        internal WindowsFrame.FullscreenSnapshot Current = new(
            NormalStyle | (int)WINDOW_STYLE.WS_MAXIMIZE, Original, NormalBounds);
        internal int ApplyCount;
        internal bool FailApply, FailNextRestore;

        internal bool Change(RECT? desired) => Frame.ChangeFullscreen(desired, () => Current, Apply, Restore);

        internal void AssertOriginal((int Style, WINDOWPLACEMENT Placement) restored)
        {
            Assert.Equal(NormalStyle, restored.Style);
            Assert.Equal(Original.showCmd, restored.Placement.showCmd);
            Assert.Equal(NormalBounds, restored.Placement.rcNormalPosition);
        }

        private bool Apply(int style, RECT bounds)
        {
            ApplyCount++;
            Assert.True(Frame.Fullscreen);
            Current = new(style, new() { showCmd = SHOW_WINDOW_CMD.SW_SHOWNORMAL, rcNormalPosition = bounds }, bounds);
            return !FailApply;
        }

        private bool Restore(int style, WINDOWPLACEMENT placement)
        {
            Restores.Add((style, placement));
            Current = new(style, placement, placement.rcNormalPosition);
            bool accepted = !FailNextRestore;
            FailNextRestore = false;
            return accepted;
        }
    }
}
