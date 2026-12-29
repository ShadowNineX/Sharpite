using System.Runtime.Versioning;
using Windows.Win32;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the Windows association lookup without registering or launching an application.</summary>
public sealed class WindowsNamedOpenerTests
{
    /// <summary>Only a configured existing local executable can identify a Shell handler.</summary>
    [Fact]
    public void ExecutableIdentityRequiresAnExistingLocalExecutable()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var directory = Directory.CreateTempSubdirectory("sharpite-opener-identity-");
        try
        {
            var executable = Path.Combine(directory.FullName, "Fixture Viewer.exe");
            var command = Path.ChangeExtension(executable, ".cmd");
            var missing = Path.Combine(directory.FullName, "Missing.exe");
            File.WriteAllBytes(executable, []);
            File.WriteAllBytes(command, []);
            Assert.Equal(DesktopOpener.LongPath(executable), WindowsNamedOpener.ExecutableIdentity(executable));
            Assert.Null(WindowsNamedOpener.ExecutableIdentity(Path.GetFileName(executable)));
            Assert.Null(WindowsNamedOpener.ExecutableIdentity(command));
            Assert.Null(WindowsNamedOpener.ExecutableIdentity(missing));
            Assert.Null(WindowsNamedOpener.ExecutableIdentity(@"\\host\share\Viewer.exe"));
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>An unregistered file extension or URI scheme cannot invoke a selected handler or the default.</summary>
    [Fact]
    public void UnknownAssociationsDoNotReachTheHandoff()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
            try { CheckUnregisteredAssociations(); }
            catch (Exception ex) { failure = ex; }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        worker.Join();
        if (failure is not null) throw new InvalidOperationException("The read-only Shell association probe failed.", failure);
    }

    [SupportedOSPlatform("windows10.0")]
    private static void CheckUnregisteredAssociations()
    {
        var initialized = PInvoke.OleInitialize();
        Assert.True(initialized.Succeeded);
        try
        {
            var directory = Directory.CreateTempSubdirectory("sharpite-opener-association-");
            try
            {
                var uniqueType = $"sharpitefixture{Guid.NewGuid():N}";
                var executable = Path.Combine(directory.FullName, "Unregistered handler.exe");
                var path = Path.Combine(directory.FullName, $"item.{uniqueType}");
                File.WriteAllBytes(executable, []);
                File.WriteAllBytes(path, []);

                static void Unexpected() => throw new InvalidOperationException("An unregistered handler was selected.");
                Assert.False(WindowsNamedOpener.OpenPath(path, executable, Unexpected));
                Assert.False(WindowsNamedOpener.OpenUrl(new Uri($"{uniqueType}://fixture/item"), executable, Unexpected));
            }
            finally { directory.Delete(recursive: true); }
        }
        finally { PInvoke.OleUninitialize(); }
    }
}
