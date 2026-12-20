using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises temporary shell links without modifying startup settings.</summary>
public sealed partial class WindowsShellTests
{
    /// <summary>Creates, reads, validates and removes a link in a private temporary directory.</summary>
    [Fact]
    public void StartupShortcutRoundTripAndInvalidFiles() => WithStartupLink((path, target) =>
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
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
    });

    /// <summary>Updates owned arguments and leaves a manually edited command untouched.</summary>
    [Fact]
    public void StartupShortcutPreservesArgumentBoundariesAndOwnership() => WithStartupLink((path, target) =>
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        Assert.True(WindowsShell.Startup(path, target, 1));
        string[] initial = ["--open", "", @"C:\A path\finish\", "Tails \"workshop\"", "café", "one\ttwo", "line\nbreak"];
        Assert.True(WindowsShell.Startup(path, target, 1, initial));
        Assert.Equal(initial, ParseArguments(ReadOrEditArguments(path)));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!)));

        string[] updated = ["--background", "two words", "\\\"quoted\""];
        Assert.True(WindowsShell.Startup(path, target, 1, updated));
        var saved = ReadOrEditArguments(path);
        Assert.Equal(updated, ParseArguments(saved));
        Assert.True(WindowsShell.Startup(path, target, -1));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!)));

        ReadOrEditArguments(path, "\"manually edited\"");
        var foreign = File.ReadAllBytes(path);
        RejectEnable(path, target, initial);
        RejectRemoval(path, target);
        Assert.Equal(foreign, File.ReadAllBytes(path));

        ReadOrEditArguments(path, "");
        var cleared = File.ReadAllBytes(path);
        RejectEnable(path, target, initial);
        RejectRemoval(path, target);
        Assert.Equal(cleared, File.ReadAllBytes(path));

        ReadOrEditArguments(path, saved);
        Assert.False(WindowsShell.Startup(path, target, 0));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!));
    });

    private static void WithStartupLink(Action<string, string> test)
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
                var directory = Directory.CreateTempSubdirectory("sharpite-startup-test-");
                var path = Path.Combine(directory.FullName, "test.lnk");
                try { test(path, Path.Combine(Environment.SystemDirectory, "notepad.exe")); }
                finally { directory.Delete(recursive: true); }
            }
            catch (Exception ex) { failure = ex; }
            finally { if (hr.Succeeded) PInvoke.CoUninitialize(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("STA shortcut test failed.", failure);
    }

    [SupportedOSPlatform("windows10.0")]
    private static void RejectRemoval(string path, string target) =>
        Assert.Throws<InvalidOperationException>(() => WindowsShell.Startup(path, target, 0));

    [SupportedOSPlatform("windows10.0")]
    private static void RejectEnable(string path, string target, string[] arguments) =>
        Assert.Throws<InvalidOperationException>(() => WindowsShell.Startup(path, target, 1, arguments));

    [SupportedOSPlatform("windows10.0")]
    private static unsafe string ReadOrEditArguments(string path, string? replacement = null)
    {
        ShellLink.CreateInstance(out IShellLinkW* link).ThrowOnFailure();
        try
        {
            link->QueryInterface(out IPersistFile* file).ThrowOnFailure();
            try
            {
                fixed (char* name = path) file->Load(name, 0);
                if (replacement is not null)
                {
                    link->SetArguments(replacement);
                    file->Save(path, true);
                }
                Span<char> arguments = new char[32768];
                link->GetArguments(arguments);
                return new string(arguments[..arguments.IndexOf('\0')]);
            }
            finally { file->Release(); }
        }
        finally { link->Release(); }
    }

    private static string[] ParseArguments(string command)
    {
        var argv = CommandLineToArgvW("fixture.exe " + command, out var count);
        Assert.NotEqual(0, argv);
        try
        {
            return Enumerable.Range(1, count - 1).Select(index =>
                Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, index * IntPtr.Size))!).ToArray();
        }
        finally { LocalFree(argv); }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CommandLineToArgvW(string command, out int count);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
