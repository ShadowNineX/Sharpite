using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the opener's operation and filesystem boundaries without starting a shell.</summary>
public sealed class DesktopOpenerTests
{
    /// <summary>A folder grant respects operation, segment and deny boundaries.</summary>
    [Fact]
    public void ScopesPathsAndOperationsIndependently()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-opener-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(fixture, "docs")).FullName;
            var outside = Directory.CreateDirectory(Path.Combine(fixture, "docs-sibling")).FullName;
            var privateFolder = Directory.CreateDirectory(Path.Combine(folder, "private")).FullName;
            var document = Path.Combine(folder, "report #100%.txt");
            File.WriteAllText(document, "fixture");
            OpenerRule[] rules =
            [
                OpenerRule.Create(folder, OpenerAccess.Reveal, descendants: true, allowed: true),
                OpenerRule.Create(privateFolder, OpenerAccess.Reveal, descendants: true, allowed: false),
                OpenerRule.Create(document, OpenerAccess.Open, descendants: false, allowed: true)
            ];
            Assert.Equal(DesktopOpener.ConfiguredPath(document), DesktopOpener.Authorize(document, OpenerAccess.Open, rules));
            Assert.Equal(DesktopOpener.ConfiguredPath(document), DesktopOpener.Authorize(document, OpenerAccess.Reveal, rules));
            Assert.Null(DesktopOpener.Authorize(Path.Combine(folder, "missing.txt"), OpenerAccess.Reveal, rules));
            Assert.Throws<OpenerAccessException>(() => DesktopOpener.Authorize(folder, OpenerAccess.Open, rules));
            Assert.Throws<OpenerAccessException>(() => DesktopOpener.Authorize(outside, OpenerAccess.Reveal, rules));
            Assert.Throws<OpenerAccessException>(() => DesktopOpener.Authorize(Path.Join(folder, "..", "docs-sibling"), OpenerAccess.Reveal, rules));
            Assert.Throws<OpenerAccessException>(() => DesktopOpener.Authorize(privateFolder, OpenerAccess.Reveal, rules));
        }
        finally { Directory.Delete(fixture, recursive: true); }
    }

    /// <summary>Invalid input is rejected before the platform opener sees a filename.</summary>
    [Fact]
    public void RejectsRelativeUrisAndWindowsDevicePaths()
    {
        Assert.Throws<ArgumentException>(() => DesktopOpener.Normalize("./notes.txt"));
        Assert.Throws<ArgumentException>(() => DesktopOpener.Normalize("file:///tmp/notes.txt"));
        Assert.Throws<ArgumentException>(() => DesktopOpener.Normalize(Path.GetTempPath() + "a\0b"));
        if (!OperatingSystem.IsWindows()) return;
        foreach (var path in new[] { @"\\?\C:\notes.txt", @"\\server\share\notes.txt", @"C:\notes.txt:stream", @"C:\NUL.txt", @"C:\notes.txt " })
            Assert.Throws<ArgumentException>(() => DesktopOpener.Normalize(path));
    }
}
