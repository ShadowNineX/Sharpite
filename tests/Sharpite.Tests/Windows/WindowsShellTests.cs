using Windows.Win32;
using Windows.Win32.System.Com;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises temporary shell links without modifying startup settings.</summary>
public sealed class WindowsShellTests
{
    /// <summary>Creates, reads, validates and removes a link in a private temporary directory.</summary>
    [Fact]
    public void StartupShortcutRoundTripAndInvalidFiles()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
            var hr = PInvoke.CoInitializeEx(COINIT.COINIT_APARTMENTTHREADED);
            try
            {
                Assert.True(hr.Succeeded);
                var directory = Path.Combine(Path.GetTempPath(), "sharpite-test-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "test.lnk");
                var target = Path.Combine(Environment.SystemDirectory, "notepad.exe");
                try
                {
                    Assert.False(WindowsShell.Startup(path, target, -1));
                    Assert.True(WindowsShell.Startup(path, target, 1));
                    Assert.True(WindowsShell.Startup(path, target, -1));
                    RejectRemoval(path, Path.Combine(Environment.SystemDirectory, "other.exe"));
                    Assert.True(File.Exists(path));
                    Assert.False(WindowsShell.Startup(path, target, 0));
                    Assert.False(File.Exists(path));
                    File.WriteAllText(path, "not a shell link");
                    RejectRemoval(path, target);
                    Assert.True(File.Exists(path));
                }
                finally { File.Delete(path); Directory.Delete(directory); }
            }
            catch (Exception ex) { failure = ex; }
            finally { if (hr.Succeeded) PInvoke.CoUninitialize(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("STA shortcut test failed.", failure);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static void RejectRemoval(string path, string target) =>
        Assert.Throws<InvalidOperationException>(() => WindowsShell.Startup(path, target, 0));
}
