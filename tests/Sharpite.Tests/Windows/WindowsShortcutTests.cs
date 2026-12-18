using Xunit;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Sharpite.Tests;

/// <summary>Validates shortcut requests without changing the user's registrations.</summary>
public sealed class WindowsShortcutTests
{
    /// <summary>Invalid requests fail before reaching the operating system.</summary>
    [Fact]
    public void RejectsInvalidRequests()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        Assert.Equal(0, WindowsShortcuts.Set(0, 1, 2, "A"));
        Assert.Equal(0, WindowsShortcuts.Set(1, -1, 2, "A"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 0xc000, 2, "A"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 1, 16, "A"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 1, 2, "F25"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 1, 2, "a"));
        Assert.Equal(0, WindowsShortcuts.Set(1, 1, 2, ""));
    }

    /// <summary>Registers and immediately releases an available temporary shortcut.</summary>
    [Fact]
    public unsafe void RegistersAndReleasesTemporaryShortcut()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var window = PInvoke.CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, HWND.HWND_MESSAGE, null, null, null);
        Assert.False(window.IsNull);
        try
        {
            for (var n = 13; n <= 24; n++)
            {
                if (WindowsShortcuts.Set((nint)window, 1, 7, $"F{n}") == 0) continue;
                try { Assert.Equal(0, WindowsShortcuts.Set((nint)window, 2, 7, $"F{n}")); }
                finally { Assert.Equal(1, WindowsShortcuts.Set((nint)window, 1, 0, null)); }
                return;
            }
            Assert.Skip("No temporary shortcut was available.");
        }
        finally { Assert.True(PInvoke.DestroyWindow(window)); }
    }
}
