using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks Windows message dialog flags without opening a native window.</summary>
public sealed class DialogMessageTests
{
    /// <summary>Explicit severity selects one icon and keeps the existing buttons.</summary>
    [Theory]
    [InlineData(DialogMessageKind.Info, 0x40)]
    [InlineData(DialogMessageKind.Warning, 0x30)]
    [InlineData(DialogMessageKind.Error, 0x10)]
    public void SeverityPreservesButtons(DialogMessageKind severity, uint icon)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000)) return;
        Assert.Equal((MESSAGEBOX_STYLE)icon, WindowsDialogs.MessageStyle(false, severity));
        Assert.Equal((MESSAGEBOX_STYLE)icon | MESSAGEBOX_STYLE.MB_OKCANCEL, WindowsDialogs.MessageStyle(true, severity));
    }

    /// <summary>Omitted severity retains legacy icons and unknown severity is rejected.</summary>
    [Fact]
    public void DefaultAndInvalidSeverity()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000)) return;
        Assert.Equal(MESSAGEBOX_STYLE.MB_OK, WindowsDialogs.MessageStyle(false, null));
        Assert.Equal(MESSAGEBOX_STYLE.MB_OKCANCEL | MESSAGEBOX_STYLE.MB_ICONQUESTION, WindowsDialogs.MessageStyle(true, null));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000))
                WindowsDialogs.MessageStyle(true, (DialogMessageKind)3);
        });
    }
}
