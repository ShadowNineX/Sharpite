using Windows.Win32;
using Windows.Win32.Foundation;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks temporary Windows tray registration and recovery.</summary>
public sealed class WindowsTrayTests
{
    /// <summary>A failed icon update preserves a previously registered tray.</summary>
    [Fact]
    public unsafe void TrayRegistrationAndRecovery()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Sharpite.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var icon = Path.Combine(root.FullName, "src", "Sharpite.Build", "sharpite.ico");
        Assert.True(File.Exists(icon), $"Missing test icon: {icon}");
        var missing = Path.Combine(Path.GetTempPath(), "sharpite-missing-" + Guid.NewGuid().ToString("N") + ".ico");
        var window = PInvoke.CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, default, null, null, null);
        Assert.False(window.IsNull);
        try
        {
            using var tray = new WindowsTray((nint)window, 0);
            Assert.False(tray.Set("Test tray", missing));
            Assert.Null(tray.Restore());
            if (!tray.Set("Test tray", icon))
            {
                // Hosted Windows sessions need not run an Explorer taskbar. Exercise the
                // unavailable path without skipping the assertions on interactive desktops.
                Assert.True(PInvoke.FindWindow("Shell_TrayWnd", null).IsNull,
                    "Tray registration failed despite an available taskbar.");
                Assert.Null(tray.Restore());
                Console.WriteLine("No shell taskbar: tray fallback verified; interactive recovery still requires a desktop.");
                return;
            }
            Assert.True(tray.Restore());
            Assert.False(tray.Set("Test tray", missing));
            Assert.True(tray.Restore());
            tray.Dispose();
            Assert.Null(tray.Restore());
        }
        finally { Assert.True(PInvoke.DestroyWindow(window)); }
    }
}
