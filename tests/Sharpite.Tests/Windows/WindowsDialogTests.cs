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
}
