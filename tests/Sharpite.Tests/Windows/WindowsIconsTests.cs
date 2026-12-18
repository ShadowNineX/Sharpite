using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks application icon loading and ownership on Windows.</summary>
public sealed class WindowsIconsTests
{
    /// <summary>Executable fallback and file overrides retain usable icons until release.</summary>
    [Fact]
    public void LoadsFallbackAndReplacesOnlyWithValidIcon()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "Sharpite.Build", "sharpite.ico"))) root = root.Parent;
        Assert.NotNull(root);
        var icon = Path.Combine(root.FullName, "src", "Sharpite.Build", "sharpite.ico");
        try
        {
            WindowsIcons.Load(Environment.ProcessPath!);
            Assert.NotEqual(0, WindowsIcons.Small);
            WindowsIcons.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe"));
            Assert.NotEqual(0, WindowsIcons.Small);
            Assert.Equal(1, WindowsIcons.UseFile(icon));
            Assert.NotEqual(0, WindowsIcons.Small);
            Assert.NotEqual(0, WindowsIcons.Large);
            var small = WindowsIcons.Small;
            var large = WindowsIcons.Large;
            Assert.Equal(0, WindowsIcons.UseFile(Path.Combine(root.FullName, "missing.ico")));
            Assert.Equal(0, WindowsIcons.UseFile("relative.ico"));
            Assert.Equal(0, WindowsIcons.UseFile(Path.ChangeExtension(icon, ".png")));
            Assert.Equal(small, WindowsIcons.Small);
            Assert.Equal(large, WindowsIcons.Large);
        }
        finally { WindowsIcons.Release(); }
        Assert.Equal(0, WindowsIcons.Small);
        Assert.Equal(0, WindowsIcons.Large);
    }
}
