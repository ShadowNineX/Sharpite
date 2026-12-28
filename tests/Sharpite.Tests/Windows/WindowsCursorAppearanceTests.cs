using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises cursor selection with fake resource handles and no desktop cursor changes.</summary>
public sealed class WindowsCursorAppearanceTests
{
    /// <summary>Visibility suppresses the current icon without discarding it.</summary>
    [Fact]
    public void HidingAndShowingKeepsTheChosenIcon()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var icon = (HCURSOR)(nint)123;
        var policy = new WindowsCursorAppearanceState(name => name == "crosshair" ? icon : default);
        Assert.False(policy.TryGetOverride(PInvoke.HTCLIENT, out _));
        Assert.True(policy.SetIcon("crosshair"));
        Assert.True(policy.TryGetOverride(PInvoke.HTCLIENT, out var cross));
        Assert.Equal(icon, cross);

        policy.SetVisible(false);
        Assert.True(policy.TryGetOverride(PInvoke.HTCLIENT, out var hidden));
        Assert.True(hidden.IsNull);
        policy.SetVisible(true);
        Assert.True(policy.TryGetOverride(PInvoke.HTCLIENT, out var restored));
        Assert.Equal(icon, restored);
    }

    /// <summary>Clearing a shape restores normal client handling and preserves native non-client hits.</summary>
    [Fact]
    public void DefersResizeAndCaptionCursorsAndClearsToBrowserDefault()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var policy = new WindowsCursorAppearanceState(_ => (HCURSOR)(nint)234);
        Assert.True(policy.SetIcon("pointer"));
        Assert.False(policy.TryGetOverride(PInvoke.HTLEFT, out _));
        Assert.False(policy.TryGetOverride(PInvoke.HTBOTTOMRIGHT, out _));
        Assert.False(policy.TryGetOverride(PInvoke.HTCAPTION, out _));
        policy.SetVisible(false);
        Assert.False(policy.TryGetOverride(PInvoke.HTMAXBUTTON, out _));
        Assert.True(policy.SetIcon(null));
        Assert.True(policy.TryGetOverride(PInvoke.HTCLIENT, out var hidden));
        Assert.True(hidden.IsNull);
        policy.SetVisible(true);
        Assert.False(policy.TryGetOverride(PInvoke.HTCLIENT, out _));
    }

    /// <summary>Unsupported requests preserve the previous shape.</summary>
    [Fact]
    public void UnavailableCursorDoesNotReplaceTheExistingPolicy()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var expected = (HCURSOR)(nint)32512;
        var policy = new WindowsCursorAppearanceState(name => name == "default" ? expected : default);
        Assert.True(policy.SetIcon("default"));
        Assert.False(policy.SetIcon("zoom-in"));
        Assert.True(policy.TryGetOverride(PInvoke.HTCLIENT, out var current));
        Assert.Equal(expected, current);
    }

    /// <summary>A frame with no native HWND never makes a client cursor selection.</summary>
    [Fact]
    public void DefersMessagesForMissingNativeClientAndKeepsSettingsPerFrame()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var frame = new WindowsFrame(1, false, false, TitleBarTheme.System);
        var peer = new WindowsFrame(2, false, false, TitleBarTheme.System);
        frame.CursorAppearance.SetVisible(false);
        Assert.False(peer.CursorAppearance.TryGetOverride(PInvoke.HTCLIENT, out _));
        Assert.Null(frame.HandleMessage(PInvoke.WM_SETCURSOR, default, (LPARAM)(nint)PInvoke.HTCLIENT));
    }

    /// <summary>Resolves representative canonical names and validates native aliases.</summary>
    [Theory]
    [InlineData("default", 32512)]
    [InlineData("vertical-text", 32513)]
    [InlineData("wait", 32514)]
    [InlineData("crosshair", 32515)]
    [InlineData("se-resize", 32642)]
    [InlineData("sw-resize", 32643)]
    [InlineData("ew-resize", 32644)]
    [InlineData("row-resize", 32645)]
    [InlineData("grab", 32646)]
    [InlineData("no-drop", 32648)]
    [InlineData("pointer", 32649)]
    [InlineData("progress", 32650)]
    [InlineData("help", 32651)]
    [InlineData("copy", 0)]
    [InlineData("none", 0)]
    public void MapsSupportedSystemCursorResources(string name, int expected)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        Assert.Equal(expected, WindowsCursorAppearance.SystemCursorId(name));
    }
}
