using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks temporary Windows tray registration and recovery.</summary>
public sealed class WindowsTrayTests
{
    /// <summary>Packs a tooltip-only update for the existing icon and preserves UTF-16 boundaries.</summary>
    [Fact]
    public void TooltipUpdatePreservesIconIdentityAndUsesTooltipFlags()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var original = new NOTIFYICONDATAW
        {
            hWnd = (HWND)(nint)81,
            uID = 29,
            hIcon = (HICON)(nint)190,
            uCallbackMessage = 0x8002,
            uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_ICON | NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE,
        };
        new string('b', 127).AsSpan().CopyTo(original.szTip.AsSpan());
        var prefix = new string('a', 126);
        var update = WindowsTray.TooltipUpdate(original, prefix + "🦊");
        Assert.Equal(original.hWnd, update.hWnd);
        Assert.Equal(original.uID, update.uID);
        Assert.Equal(original.hIcon, update.hIcon);
        Assert.Equal(original.uCallbackMessage, update.uCallbackMessage);
        Assert.Equal(NOTIFY_ICON_DATA_FLAGS.NIF_TIP | NOTIFY_ICON_DATA_FLAGS.NIF_SHOWTIP, update.uFlags);
        Assert.Equal(prefix + "\0\0", update.szTip.AsSpan().ToString());
        Assert.Equal('b', original.szTip.AsSpan()[0]);
        var cleared = WindowsTray.TooltipUpdate(update, "");
        Assert.Equal(new string('\0', 128), cleared.szTip.AsSpan().ToString());
        using var unregistered = new WindowsTray(0, 0);
        Assert.False(unregistered.SetTooltip("Unavailable"));
    }

    /// <summary>Routes only the shell's pointer activation to an opt-in left-click menu.</summary>
    [Theory]
    [InlineData(true, 0x0400u, 0x007bu)]
    [InlineData(false, 0x0202u, 0x0205u)]
    public void LeftClickMenuUsesVersionedPointerCallback(bool versionFour, uint leftClick, uint contextClick)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var trayOptions = new TrayOptions();
        Assert.False(trayOptions.MenuOnLeftClick);
        Assert.Same(trayOptions, trayOptions.ShowMenuOnLeftClick());
        Assert.True(trayOptions.MenuOnLeftClick);
        Assert.False(trayOptions.ShowMenuOnLeftClick(false).MenuOnLeftClick);

        Assert.False(WindowsTray.IsMenuCallback(leftClick, versionFour, leftClickHasMenu: false));
        Assert.True(WindowsTray.IsMenuCallback(leftClick, versionFour, leftClickHasMenu: true));
        Assert.True(WindowsTray.IsMenuCallback(contextClick, versionFour, leftClickHasMenu: false));
        Assert.False(WindowsTray.IsMenuCallback(leftClick, !versionFour, leftClickHasMenu: true));
        Assert.False(WindowsTray.IsMenuCallback(contextClick, !versionFour, leftClickHasMenu: true));
        Assert.False(WindowsTray.IsMenuCallback(0x0401, versionFour, leftClickHasMenu: true)); // NIN_KEYSELECT
        Assert.False(WindowsTray.IsMenuCallback(0x0203, versionFour, leftClickHasMenu: true)); // WM_LBUTTONDBLCLK
        using var unregistered = new WindowsTray(0, 0);
        Assert.False(unregistered.OpensMenu(leftClick, leftClickHasMenu: true));
        Assert.False(unregistered.OpensMenu(contextClick, leftClickHasMenu: true));
    }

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
