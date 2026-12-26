using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks Service Management status mapping without changing login items.</summary>
public sealed class MacLoginItemTests
{
    /// <summary>Native status values map without hiding an unknown response.</summary>
    /// <param name="raw">The numeric native status.</param>
    /// <param name="expected">The public status.</param>
    [Theory]
    [InlineData(0, MacLoginItemStatus.NotRegistered)]
    [InlineData(1, MacLoginItemStatus.Enabled)]
    [InlineData(2, MacLoginItemStatus.RequiresApproval)]
    [InlineData(3, MacLoginItemStatus.NotFound)]
    [InlineData(4, MacLoginItemStatus.Unavailable)]
    [InlineData(-1, MacLoginItemStatus.Unavailable)]
    public void MapsNativeStatus(long raw, MacLoginItemStatus expected) => Assert.Equal(expected, MacLoginItem.MapStatus(raw));

    /// <summary>Non-macOS platforms fail explicitly without touching platform settings.</summary>
    [Fact]
    public void UnsupportedPlatformReportsUnavailable()
    {
        if (OperatingSystem.IsMacOSVersionAtLeast(13)) return;
        Assert.Equal(MacLoginItemStatus.Unavailable, MacLoginItem.GetStatus());
        Assert.Equal(new(MacLoginItemStatus.Unavailable, false), MacLoginItem.Register());
        Assert.Equal(new(MacLoginItemStatus.Unavailable, false), MacLoginItem.Unregister());
    }

    /// <summary>Reading status is safe on macOS and never registers or unregisters the app.</summary>
    [Fact]
    public void ReadOnlyStatusIsRecognized()
    {
        var status = MacLoginItem.GetStatus();
        Assert.True(Enum.IsDefined(status));
    }
}
