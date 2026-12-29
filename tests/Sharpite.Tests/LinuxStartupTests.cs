using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Verifies Linux login startup registration against disposable profile directories.</summary>
public sealed class LinuxStartupTests
{
    /// <summary>A relative XDG configuration directory is ignored.</summary>
    [Fact]
    public void ConfigurationPathUsesOnlyAnAbsoluteOverride()
    {
        var home = AppContext.BaseDirectory;
        var configured = Path.Combine(home, "xdg");
        Assert.Equal(Path.Combine(configured, "autostart"), LinuxStartup.ConfigDirectory(configured, home));
        Assert.Equal(Path.Combine(home, ".config", "autostart"), LinuxStartup.ConfigDirectory("relative", home));
        Assert.Equal(Path.Combine(home, ".config", "autostart"), LinuxStartup.ConfigDirectory(null, home));
    }

    /// <summary>Exec uses the two escaping layers and rejects unsupported executable characters.</summary>
    [Fact]
    public void QuotesOneExecutableWithoutArgumentsOrFieldCodes()
    {
        Assert.Equal("\"/opt/My\\s\\\\$app\\\\\\\\beta\\\\\"quote\\\\`\"", LinuxStartup.QuoteExec("/opt/My $app\\beta\"quote`"));
        Assert.Throws<PlatformNotSupportedException>(() => LinuxStartup.QuoteExec("/opt/line\nbreak"));
        Assert.Throws<PlatformNotSupportedException>(() => LinuxStartup.QuoteExec("/opt/equals=sign"));
        Assert.Throws<PlatformNotSupportedException>(() => LinuxStartup.QuoteExec("/opt/field%f"));
    }

    /// <summary>Repeated and concurrent enables publish a single owned entry and disabling is idempotent.</summary>
    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task RepeatedChangesReconcileOneStartupEntry()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        Assert.False(fixture.Set(-1));
        Assert.False(fixture.Set(0));
        Assert.False(Directory.Exists(fixture.Autostart));

        var cancellation = TestContext.Current.CancellationToken;
        var enabled = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => fixture.Set(1), cancellation)));
        Assert.All(enabled, value => Assert.True(value));
        Assert.Equal(fixture.Entry, Assert.Single(Directory.GetFiles(fixture.Autostart)));
        Assert.True(fixture.Set(-1));
        Assert.False(fixture.Set(0));
        Assert.False(fixture.Set(0));
        Assert.False(fixture.Set(-1));
        Assert.Empty(Directory.GetFiles(fixture.Autostart));
    }

    /// <summary>Entries with a different target, extra launch arguments or a symbolic link stay untouched.</summary>
    [Fact]
    [SupportedOSPlatform("linux")]
    public void PreservesCollidingAndTamperedEntries()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        Assert.True(fixture.Set(1));
        var original = File.ReadAllText(fixture.Entry);
        var executable = LinuxStartup.QuoteExec(Fixture.Executable);
        var differentTarget = original.Replace($"Exec={executable}", "Exec=\"/opt/different-installation\"", StringComparison.Ordinal);
        File.WriteAllText(fixture.Entry, differentTarget);
        Assert.Throws<InvalidOperationException>(() => fixture.Set(1));
        Assert.Throws<InvalidOperationException>(() => fixture.Set(0));
        Assert.Equal(differentTarget, File.ReadAllText(fixture.Entry));

        var modified = original.Replace($"Exec={executable}", $"Exec={executable} unexpected", StringComparison.Ordinal);
        File.WriteAllText(fixture.Entry, modified);
        Assert.Throws<InvalidOperationException>(() => fixture.Set(-1));
        Assert.Throws<InvalidOperationException>(() => fixture.Set(1));
        Assert.Throws<InvalidOperationException>(() => fixture.Set(0));
        Assert.Equal(modified, File.ReadAllText(fixture.Entry));

        var foreign = Path.Combine(Path.GetDirectoryName(fixture.Autostart)!, "other.desktop");
        File.Move(fixture.Entry, foreign);
        File.CreateSymbolicLink(fixture.Entry, foreign);
        Assert.Throws<InvalidOperationException>(() => fixture.Set(0));
        Assert.Equal(foreign, File.ResolveLinkTarget(fixture.Entry, false)?.FullName);
        Assert.Equal(modified, File.ReadAllText(foreign));
    }

    /// <summary>Configured arguments replace an existing owned entry and the legacy form remains supported.</summary>
    [Fact]
    [SupportedOSPlatform("linux")]
    public void ReconcilesArgumentsAndLegacyEntries()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        Assert.True(fixture.Set(1));
        var legacy = File.ReadAllText(fixture.Entry);
        string[] initial = ["--quiet", "", "space quoted", "%f %%", "alpha=beta", "東京"];
        Assert.True(fixture.Set(1, initial));

        var original = File.ReadAllText(fixture.Entry);
        var executable = LinuxStartup.QuoteExec(Fixture.Executable);
        var encoded = """
            "--quiet" "" "space\squoted" "%%f\s%%%%" "alpha=beta" "東京"
            """;
        Assert.Contains($"\nExec={executable} {encoded}\n", original, StringComparison.Ordinal);
        Assert.True(fixture.Set(1, initial));
        Assert.Equal(original, File.ReadAllText(fixture.Entry));

        Assert.True(fixture.Set(-1, "--next"));
        Assert.Equal(original, File.ReadAllText(fixture.Entry));
        Assert.True(fixture.Set(1, "--next"));
        var replaced = File.ReadAllText(fixture.Entry);
        Assert.Contains($"\nExec={executable} \"--next\"\n", replaced, StringComparison.Ordinal);
        Assert.DoesNotContain("--quiet", replaced, StringComparison.Ordinal);

        Assert.True(fixture.Set(1));
        Assert.Equal(legacy, File.ReadAllText(fixture.Entry));
        Assert.True(fixture.Set(1, "--next"));
        Assert.False(fixture.Set(0));
        Assert.False(File.Exists(fixture.Entry));
    }

    /// <summary>Literal arguments use an owned private launcher which is retired on successful replacement.</summary>
    [Fact]
    [SupportedOSPlatform("linux")]
    public void ReconcilesLiteralArgumentsThroughAnOwnedLauncher()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        string[] literals = [@"C:\Some Path\File", "$HOME", "literal`tick", "apostrophe's", "", "newline\nvalue\n"];
        Assert.True(fixture.Set(1, literals));
        var launcher = Assert.Single(Directory.GetFiles(fixture.Autostart, "*.sh"));
        var entry = File.ReadAllText(fixture.Entry);
        Assert.Contains("Exec=\"/bin/sh\" " + LinuxStartup.QuoteExec(launcher) + "\n", entry, StringComparison.Ordinal);
        Assert.DoesNotContain("$HOME", entry, StringComparison.Ordinal);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(launcher));
        Assert.Contains("'$HOME' 'literal`tick' 'apostrophe'\\''s' '' 'newline\nvalue\n'", File.ReadAllText(launcher),
            StringComparison.Ordinal);
        Assert.True(fixture.Set(-1));
        Assert.True(fixture.Set(1, literals));
        Assert.Equal(entry, File.ReadAllText(fixture.Entry));
        Assert.True(fixture.Set(1, "--original"));
        Assert.False(File.Exists(launcher));
    }

    /// <summary>A failed replacement leaves its valid predecessor and foreign launcher files untouched.</summary>
    [Fact]
    [SupportedOSPlatform("linux")]
    public void PreservesForeignLaunchersAndExistingEntries()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        Assert.True(fixture.Set(1, "$HOME"));
        var launcher = Assert.Single(Directory.GetFiles(fixture.Autostart, "*.sh"));
        Assert.True(fixture.Set(1, "--original"));
        var original = File.ReadAllText(fixture.Entry);
        File.WriteAllText(launcher, "foreign contents");
        Assert.Throws<InvalidOperationException>(() => fixture.Set(1, "$HOME"));
        Assert.Equal(original, File.ReadAllText(fixture.Entry));
        Assert.Equal("foreign contents", File.ReadAllText(launcher));
        Assert.True(fixture.Set(-1));

        Assert.True(fixture.Set(1, "$NOT_HOME"));
        var replacement = Assert.Single(Directory.GetFiles(fixture.Autostart, "*.sh"), path => path != launcher);
        File.Delete(replacement);
        File.CreateSymbolicLink(replacement, launcher);
        Assert.False(fixture.Set(-1));
        Assert.False(fixture.Set(0));
        Assert.False(File.Exists(fixture.Entry));
        Assert.Equal(launcher, File.ResolveLinkTarget(replacement, false)?.FullName);
        Assert.Equal("foreign contents", File.ReadAllText(launcher));
    }

    /// <summary>Launcher fallback rejects a writable or symbolic-link ancestor without changing direct registrations.</summary>
    [Fact]
    [SupportedOSPlatform("linux")]
    public void RequiresTrustedAncestryForLauncherFallback()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        using var alias = new Fixture();
        Assert.True(fixture.Set(1, "--original"));
        var original = File.ReadAllText(fixture.Entry);
        var originalMode = File.GetUnixFileMode(fixture.Root);
        try
        {
            File.SetUnixFileMode(fixture.Root, originalMode | UnixFileMode.GroupWrite);
            Assert.Throws<InvalidOperationException>(() => fixture.Set(1, "$HOME"));
            Assert.True(fixture.Set(-1));
            Assert.Equal(original, File.ReadAllText(fixture.Entry));
        }
        finally
        {
            File.SetUnixFileMode(fixture.Root, originalMode);
        }

        var link = Path.Combine(alias.Root, "alias");
        Directory.CreateSymbolicLink(link, fixture.Root);
        Assert.Throws<InvalidOperationException>(() =>
            LinuxStartup.Set(Path.Combine(link, "autostart"), "org.sharpite.tests.startup", "Startup Test", Fixture.Executable, 1, ["$HOME"]));
        Assert.Equal(original, File.ReadAllText(fixture.Entry));
        Assert.Empty(Directory.GetFiles(fixture.Autostart, "*.sh"));

        Assert.True(fixture.Set(1, "$HOME"));
        try
        {
            File.SetUnixFileMode(fixture.Root, originalMode | UnixFileMode.GroupWrite);
            Assert.False(fixture.Set(-1));
            Assert.False(fixture.Set(0));
            Assert.False(File.Exists(fixture.Entry));
        }
        finally
        {
            File.SetUnixFileMode(fixture.Root, originalMode);
        }
    }

    /// <summary>Qualifies the literal launcher with GIO and the systemd XDG generator in private XDG roots.</summary>
    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task DesktopLoadersPreserveLiteralArguments()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("SHARPITE_VERIFY_XDG_STARTUP_LOADERS") != "1")
            return;

        using var fixture = new Fixture("sharpite startup \"quoted\" root-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var python = File.ResolveLinkTarget("/usr/bin/python3", true)?.FullName ?? "/usr/bin/python3";
        string capture = Path.Combine(fixture.Root, "received.json");
        string[] literals = [@"C:\Some Path\File", "$HOME", "`printf replaced`", "apostrophe's", "", "newline\nvalue\n"];
        const string receiver = "import json,os,sys; p=sys.argv[1]; open(p+'.new','w').write(json.dumps(sys.argv[2:])); os.replace(p+'.new',p)";
        Assert.True(fixture.SetTarget(python, ["-c", receiver, capture, .. literals]));

        string generator = "/usr/lib/systemd/user-generators/systemd-xdg-autostart-generator";
        string generated = Directory.CreateDirectory(Path.Combine(fixture.Root, "generated")).FullName;
        string defaults = Directory.CreateDirectory(Path.Combine(fixture.Root, "empty-config")).FullName;

        await Run("/usr/bin/gio", "launch", fixture.Entry);
        while (!File.Exists(capture)) await Task.Delay(20, timeout.Token);
        Assert.Equal(literals, JsonSerializer.Deserialize<string[]>(File.ReadAllText(capture)));
        File.Delete(capture);

        await Run(generator, generated, generated, generated);
        var unit = Assert.Single(Directory.GetFiles(generated, "*.service"));
        var execStart = Assert.Single(File.ReadLines(unit), line => line.StartsWith("ExecStart=:", StringComparison.Ordinal));
        var launcher = Assert.Single(Directory.GetFiles(fixture.Autostart, "*.sh"));
        // The generator emits only the fixed interpreter and path. Run that generated
        // command directly in the disposable fixture, without contacting a user manager.
        const string runUnit = "import shlex,subprocess,sys; argv=shlex.split(sys.argv[1]); assert argv==['/bin/sh',sys.argv[2]],argv; subprocess.run(argv,check=True)";
        await Run(python, "-c", runUnit, execStart["ExecStart=:".Length..], launcher);
        Assert.Equal(literals, JsonSerializer.Deserialize<string[]>(File.ReadAllText(capture)));

        async Task Run(string executable, params string[] arguments)
        {
            var start = new ProcessStartInfo(executable) { WorkingDirectory = fixture.Root };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.Environment["XDG_CONFIG_HOME"] = fixture.Root;
            start.Environment["XDG_CONFIG_DIRS"] = defaults;
            start.Environment["XDG_CURRENT_DESKTOP"] = "SharpiteFixture";
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the desktop loader.");
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
        }
    }

    /// <summary>Entries with edited argument text resist both replacement and removal.</summary>
    [Fact]
    [SupportedOSPlatform("linux")]
    public void PreservesEditedArgumentEntries()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        Assert.True(fixture.Set(1, "--original"));
        var tampered = File.ReadAllText(fixture.Entry).Replace("--original", "--edited", StringComparison.Ordinal);
        File.WriteAllText(fixture.Entry, tampered);
        Assert.Throws<InvalidOperationException>(() => fixture.Set(-1, "--edited"));
        Assert.Throws<InvalidOperationException>(() => fixture.Set(1, "--edited"));
        Assert.Throws<InvalidOperationException>(() => fixture.Set(0));
        Assert.Equal(tampered, File.ReadAllText(fixture.Entry));
    }

    [SupportedOSPlatform("linux")]
    private sealed class Fixture(string prefix = "sharpite-startup-test-") : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory(prefix);
        private const string AppId = "org.sharpite.tests.startup";
        internal static string Executable => Path.Combine(AppContext.BaseDirectory, "Sharpite.Tests");
        internal string Root => root.FullName;
        internal string Autostart => Path.Combine(root.FullName, "autostart");
        internal string Entry => Path.Combine(Autostart, $"Sharpite-{SharpiteApp.StorageKey(AppId)}.desktop");

        internal bool Set(int mode) => LinuxStartup.Set(Autostart, AppId, "Startup Test", Executable, mode);
        internal bool Set(int mode, params string[] arguments) => LinuxStartup.Set(Autostart, AppId, "Startup Test", Executable, mode, arguments);
        internal bool SetTarget(string executable, string[] arguments) => LinuxStartup.Set(Autostart, AppId, "Startup Test", executable, 1, arguments);
        public void Dispose() => root.Delete(true);
    }
}
