using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises both desktop path syntaxes without accessing files.</summary>
public sealed class DesktopPathTextTests
{
    /// <summary>Normalizes components and retains the correct path boundary.</summary>
    [Theory]
    [InlineData(false, "/a//b/.././", "/a/")]
    [InlineData(false, "../../a/../../", "../../../")]
    [InlineData(false, "/../../../x", "/x")]
    [InlineData(false, "/", "/")]
    [InlineData(false, "", ".")]
    [InlineData(false, "a/..", ".")]
    [InlineData(false, @"folder\/leaf", @"folder\/leaf")]
    [InlineData(true, @"C:/a\b/.././", @"C:\a\")]
    [InlineData(true, @"\a\..\..\b", @"\b")]
    [InlineData(true, @"\\host\share\..\..\next", @"\\host\share\next")]
    [InlineData(true, @"\\host\share", @"\\host\share\")]
    public void NormalizesWithoutCrossingRoots(bool windows, string input, string expected) =>
        Assert.Equal(expected, DesktopPathText.Normalize(input, windows));

    /// <summary>Distinguishes explicit resolution from joining.</summary>
    [Fact]
    public void ResolvesAgainstAnExplicitBaseAndJoinsWithoutResettingOnSeparators()
    {
        Assert.Equal("/next/file", DesktopPathText.Resolve("/base", ["old", "/next", "file"], false));
        Assert.Equal("/base", DesktopPathText.Resolve("/base", [], false));
        Assert.Equal("a/b/c", DesktopPathText.Join(["a", "/b", "", "c/"], false));
        Assert.Equal("a/b", DesktopPathText.Join(["a", "lost/..", "b"], false));
        Assert.Equal(".", DesktopPathText.Join([], false));
        Assert.Equal(@"D:\leaf", DesktopPathText.Resolve(@"C:\base", [@"D:\new", @"\leaf"], true));
        Assert.Equal(@"\\host\share\leaf", DesktopPathText.Resolve(@"\\host\share\base", [@"\leaf"], true));
        Assert.Equal(@"C:\base\b", DesktopPathText.Join([@"C:\base", "/b/"], true));
        Assert.Throws<ArgumentException>(() => DesktopPathText.Resolve("/base", ["C:next"], true));
        Assert.Throws<ArgumentException>(() => DesktopPathText.Resolve(@"C:\base", ["D:next"], true));
        Assert.Throws<ArgumentException>(() => DesktopPathText.Join([@"C:\base", @"D:\next"], true));
    }

    /// <summary>Inspects filenames, directory names and extensions without resolving parents.</summary>
    [Theory]
    [InlineData(false, "/a/report.tar.gz/", "/a", "report.tar.gz", "gz")]
    [InlineData(false, ".gitignore", "", ".gitignore", null)]
    [InlineData(false, "file.", "", "file.", "")]
    [InlineData(false, "/", null, null, null)]
    [InlineData(false, "foo/..", "foo", null, null)]
    [InlineData(false, @"C:\a.txt", "", @"C:\a.txt", "txt")]
    [InlineData(true, @"C:/a\report.tar.gz//", @"C:\a", "report.tar.gz", "gz")]
    [InlineData(true, @"C:foo", "C:", "foo", null)]
    [InlineData(true, @"\\host\share\file", @"\\host\share\", "file", null)]
    public void InspectsTheLastComponent(bool windows, string path, string? parent, string? name, string? extension)
    {
        Assert.Equal(parent, DesktopPathText.DirectoryName(path, windows));
        Assert.Equal(name, DesktopPathText.BaseName(path, null, windows));
        Assert.Equal(extension, DesktopPathText.Extension(path, windows));
    }

    /// <summary>Handles per-platform roots and distinguishes exact suffixes.</summary>
    [Fact]
    public void DistinguishesVolumesAndPreservesOrdinaryPosixText()
    {
        Assert.True(DesktopPathText.IsAbsolute("C:/x", true));
        Assert.True(DesktopPathText.IsAbsolute(@"\\host\share", true));
        Assert.False(DesktopPathText.IsAbsolute(@"\x", true));
        Assert.False(DesktopPathText.IsAbsolute("C:x", true));
        Assert.False(DesktopPathText.IsAbsolute("C:/x", false));
        Assert.True(DesktopPathText.IsAbsolute("/x", false));
        Assert.Equal(@"path\", DesktopPathText.Join([@"path\"], false));
        Assert.Equal(@"path\/end", DesktopPathText.Join([@"path\", "end"], false));
        Assert.Equal("sample.", DesktopPathText.BaseName("sample.txt", "txt", true));
        Assert.Equal("sample.TXT", DesktopPathText.BaseName("sample.TXT", ".txt", true));
        Assert.Equal("sample", DesktopPathText.BaseName("sample.txt", ".txt", true));
        Assert.Equal(("\\", ";"), (DesktopPathText.Separator(true), DesktopPathText.Delimiter(true)));
        Assert.Equal(("/", ":"), (DesktopPathText.Separator(false), DesktopPathText.Delimiter(false)));
    }

    /// <summary>Rejects device paths, incomplete shares and alternate data streams.</summary>
    [Theory]
    [InlineData(@"\\?\C:\file")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\??\C:\file")]
    [InlineData(@"\\server")]
    [InlineData(@"\\server\")]
    [InlineData(@"\\server\..\x")]
    [InlineData(@"C:\file:stream")]
    public void RejectsUnsupportedWindowsNamespaces(string path)
    {
        Assert.Throws<ArgumentException>(() => DesktopPathText.Normalize(path, true));
        Assert.False(DesktopPathText.IsAbsolute(path, true));
    }

    /// <summary>Rejects NULs and bounds both the text and segment counts.</summary>
    [Fact]
    public void BoundsInputWork()
    {
        Assert.Throws<ArgumentException>(() => DesktopPathText.Normalize("x\0y", false));
        Assert.Throws<ArgumentException>(() => DesktopPathText.Join(new string[DesktopPathText.MaxParts + 1], false));
        Assert.Throws<ArgumentException>(() =>
            DesktopPathText.Resolve("/base", [new string('x', DesktopPathText.MaxCharacters)], false));
        Assert.Throws<ArgumentException>(() =>
            DesktopPathText.BaseName(new string('x', DesktopPathText.MaxCharacters), ".txt", false));
        Assert.Throws<ArgumentException>(() => DesktopPathText.IsAbsolute("C:\\a\0b", true));
    }
}
