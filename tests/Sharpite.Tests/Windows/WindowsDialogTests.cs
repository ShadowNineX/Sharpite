using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks Windows dialog filtering without displaying a dialog.</summary>
public class WindowsDialogTests
{
    /// <summary>Extensions are translated to the shell's filter syntax.</summary>
    [Fact]
    public void FilterPatternUsesShellSyntax()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000)) return;
        Assert.Equal("*.jpg;*.png", WindowsDialogs.FilterPattern("jpg,png"));
        Assert.Equal("", WindowsDialogs.FilterPattern(null));
    }

    /// <summary>Named groups and legacy extensions each yield the expected Windows filter list.</summary>
    [Fact]
    public void FilterSpecificationsPreserveGroupsAndLegacyFallback()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000)) return;
        Assert.Equal(new[] { ("Images", "*.jpg;*.jpeg"), ("Zip archive", "*.zip") },
            WindowsDialogs.FilterSpecifications(null, [("Images", "jpg,jpeg"), ("Zip archive", "zip")]));
        Assert.Equal(new[] { ("Files (*.png;*.gif)", "*.png;*.gif") },
            WindowsDialogs.FilterSpecifications("png,gif", null));
        Assert.Empty(WindowsDialogs.FilterSpecifications(null, null));
    }
}
