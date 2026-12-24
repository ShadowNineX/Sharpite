using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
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
                AssertShellUnavailable();
                Assert.Null(tray.Restore());
                Console.WriteLine("Native shell refused registration: tray fallback verified; interactive recovery still requires a desktop.");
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
    // A taskbar window can exist even when its notification area refuses registration.
    // Use a separate Windows SDK executable, not the managed implementation, to distinguish
    // shell availability from a regression in the managed interop or icon lifetime.
    [SupportedOSPlatform("windows10.0")]
    internal static void AssertShellUnavailable()
    {
        if (PInvoke.FindWindow("Shell_TrayWnd", null).IsNull) return;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Sharpite.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var probe = Path.Combine(root.FullName, "artifacts", "native-tests", RuntimeInformation.RuntimeIdentifier, "tray-shell.exe");
        Assert.True(File.Exists(probe), "Build the native shell probe with eng/build.ps1 -Test before checking tray availability.");
        using var process = Process.Start(new ProcessStartInfo(probe) { UseShellExecute = false });
        Assert.NotNull(process);
        if (!process.WaitForExit(5_000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("Native shell registration probe timed out.");
        }
        Assert.True(process.ExitCode == 2,
            $"Expected the independent native shell to refuse an icon (exit 2); got {process.ExitCode}. Native success indicates a managed regression.");
    }
}
