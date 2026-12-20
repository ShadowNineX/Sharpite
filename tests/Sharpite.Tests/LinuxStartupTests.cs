using System.Runtime.Versioning;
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

    /// <summary>Arguments the systemd XDG generator mishandles never change the startup entry.</summary>
    [Theory]
    [InlineData("C:\\Some Path\\File")]
    [InlineData("$HOME")]
    [InlineData("literal`tick")]
    [SupportedOSPlatform("linux")]
    public void RejectsNonportableArgumentsWithoutChangingStartup(string argument)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new Fixture();
        Assert.Throws<ArgumentException>(() => fixture.Set(1, argument));
        Assert.False(Directory.Exists(fixture.Autostart));

        Assert.True(fixture.Set(1, "--original"));
        var original = File.ReadAllText(fixture.Entry);
        Assert.Throws<ArgumentException>(() => fixture.Set(1, argument));
        Assert.Equal(original, File.ReadAllText(fixture.Entry));
        Assert.True(fixture.Set(-1, argument));
        Assert.False(fixture.Set(0, argument));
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
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("sharpite-startup-test-");
        private const string AppId = "org.sharpite.tests.startup";
        internal static string Executable => Path.Combine(AppContext.BaseDirectory, "Sharpite.Tests");
        internal string Autostart => Path.Combine(root.FullName, "autostart");
        internal string Entry => Path.Combine(Autostart, $"Sharpite-{SharpiteApp.StorageKey(AppId)}.desktop");

        internal bool Set(int mode) => LinuxStartup.Set(Autostart, AppId, "Startup Test", Executable, mode);
        internal bool Set(int mode, params string[] arguments) => LinuxStartup.Set(Autostart, AppId, "Startup Test", Executable, mode, arguments);
        public void Dispose() => root.Delete(true);
    }
}
