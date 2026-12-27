using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the picker contract before any modal UI opens.</summary>
public sealed class FileDialogTests
{
    /// <summary>Reading paths without starting a browser must respect disabled XDG directories.</summary>
    [Fact]
    public void ReadsPathsBeforeRun()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        var paths = app.Paths;
        Assert.True(Path.IsPathFullyQualified(paths.Temp));
        if (OperatingSystem.IsWindows()) Assert.False(string.IsNullOrEmpty(paths.Downloads));
        if (paths.Downloads is not null) Assert.True(Path.IsPathFullyQualified(paths.Downloads));
        var home = Path.GetFullPath("profile");
        Assert.Null(UserDirectories.ConfiguredPath(null, home));
        Assert.Null(UserDirectories.ConfiguredPath(home + Path.DirectorySeparatorChar, home));
        var moved = Path.Combine(home, "Relocated");
        Assert.Equal(moved, UserDirectories.ConfiguredPath(moved, home));
    }

    /// <summary>Native adapters receive only normalized bare extensions and absolute directories.</summary>
    [Fact]
    public void NormalizesPickerOptions()
    {
        var folder = Path.GetFullPath("fixtures");
        var json = JsonSerializer.Serialize(new { title = "Import", initialDirectory = folder, extensions = new[] { ".Zip", "ZIP", "7z" } });
        var options = JsonSerializer.Deserialize(json, DesktopJson.Default.FileDialogOptions)!;
        Assert.Equal(folder, options.ValidateDirectory());
        Assert.Equal("Import", options.Title);
        Assert.Equal("zip,7z", options.Filter(DialogKind.OpenFiles));
        Assert.Null(new FileDialogOptions().Filter(DialogKind.OpenFile));
        Assert.Null(new FileDialogOptions().ValidateDirectory());
        Assert.Throws<ArgumentException>(() => options.Filter(DialogKind.OpenFolder));
        Assert.Throws<ArgumentException>(() => options.Filter(DialogKind.OpenFolders));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, DesktopJson.Default.FolderDialogOptions));
    }

    /// <summary>Rejects patterns, separators, invalid types and excessive filter lists.</summary>
    [Fact]
    public void RejectsUnexpectedFilters()
    {
        foreach (var invalid in new[] { null, "", " ", ".", "*", "*.zip", "zip,exe", "zip;*.*", "/tmp", "a\0b", new string('a', 33) })
            Assert.ThrowsAny<ArgumentException>(() => new FileDialogOptions { Extensions = [invalid!] }.Filter(DialogKind.SaveFile));
        Assert.Throws<ArgumentException>(() => new FileDialogOptions { Extensions = new string[65] }.Filter(DialogKind.OpenFile));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"extensions":"zip"}""", DesktopJson.Default.FileDialogOptions));
    }

    /// <summary>The optional Windows suggestion applies only to the single-file Open dialog.</summary>
    [Fact]
    public void OpenFileSuggestionHasAnExplicitDialogAndPlatformScope()
    {
        var options = JsonSerializer.Deserialize("""{"suggestedName":"A file #1.txt"}""", DesktopJson.Default.FileDialogOptions)!;
        Assert.Null(new FileDialogOptions().ValidateSuggestedName(DialogKind.OpenFile));
        foreach (var kind in new[] { DialogKind.OpenFiles, DialogKind.SaveFile, DialogKind.OpenFolder, DialogKind.OpenFolders })
            Assert.Throws<ArgumentException>(() => options.ValidateSuggestedName(kind));
        if (OperatingSystem.IsWindows()) Assert.Equal("A file #1.txt", options.ValidateSuggestedName(DialogKind.OpenFile));
        else Assert.Throws<PlatformNotSupportedException>(() => options.ValidateSuggestedName(DialogKind.OpenFile));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"suggestedName":"x"}""", DesktopJson.Default.FolderDialogOptions));
    }

    /// <summary>Rejects names that could be interpreted as a path or a Windows shell pattern.</summary>
    [Fact]
    public void WindowsOpenFileSuggestionRequiresAValidLocalBasename()
    {
        if (!OperatingSystem.IsWindows()) return;
        var invalid = new[] { "", ".", "..", " note.txt", "note.txt ", "note.", "a/b", @"a\b", @"C:\file.txt",
            @"\\host\share\file", "a.txt:stream", "*.txt", "note?.txt", "\"a\" \"b\"", "nul.txt", "COM¹",
            "note\n.txt", "a\0b", new string('a', 256) };
        foreach (var name in invalid)
            Assert.Throws<ArgumentException>(() => new FileDialogOptions { SuggestedName = name }.ValidateSuggestedName(DialogKind.OpenFile));
        Assert.Equal("报告.txt", new FileDialogOptions { SuggestedName = "报告.txt" }.ValidateSuggestedName(DialogKind.OpenFile));
    }

    /// <summary>Starting directories cannot be relative, control sequences, or network paths.</summary>
    [Fact]
    public void RejectsNonlocalDirectories()
    {
        foreach (var invalid in new[] { "", ".", "folder", "https://example.test", "//host/share", @"\\host\share",
            @"\\?\C:\device", Path.GetTempPath() + "a\0b" })
            Assert.ThrowsAny<ArgumentException>(() => new FolderDialogOptions { InitialDirectory = invalid }.ValidateDirectory());
    }
}
