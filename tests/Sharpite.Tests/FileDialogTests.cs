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

    /// <summary>Named groups retain declaration order and normalize their extensions independently.</summary>
    [Fact]
    public void NormalizesNamedFileFilterGroups()
    {
        var options = JsonSerializer.Deserialize("""
            {
                "filters": [
                    {"name":"Images","extensions":[".JPG","jpg","PNG"]},
                    {"name":"Archives","extensions":["zip","7Z"]}
                ]
            }
            """, DesktopJson.Default.FileDialogOptions)!;
        foreach (var kind in new[] { DialogKind.OpenFile, DialogKind.OpenFiles, DialogKind.SaveFile })
            Assert.Equal(new[] { ("Images", "jpg,png"), ("Archives", "zip,7z") }, options.FilterGroups(kind));
        foreach (var kind in new[] { DialogKind.OpenFolder, DialogKind.OpenFolders, DialogKind.Confirm })
            Assert.Throws<ArgumentException>(() => options.FilterGroups(kind));
        Assert.Throws<ArgumentException>(() => (options with { Extensions = ["png"] }).FilterGroups(DialogKind.OpenFile));
        Assert.NotNull((options with { Extensions = [] }).FilterGroups(DialogKind.OpenFile));
        var flat = options with { Filters = [], Extensions = ["PNG"] };
        Assert.Null(flat.FilterGroups(DialogKind.OpenFile));
        Assert.Equal("png", flat.Filter(DialogKind.OpenFile));
        Assert.Null(new FileDialogOptions().FilterGroups(DialogKind.OpenFile));
    }

    /// <summary>Named filters arrive at the Unix adapter in order with their labels and normalized extensions.</summary>
    [Fact]
    public void NamedFileFiltersPreserveUnicodeAndPunctuationInNativeWire()
    {
        var options = new FileDialogOptions
        {
            Filters =
            [
                new FileDialogFilter { Name = "画像, Photos", Extensions = [".PNG", "png", "JPG"] },
                new FileDialogFilter { Name = "Archives & backups", Extensions = ["ZIP", "7z"] }
            ]
        };
        Assert.Equal("画像, Photos\tpng,jpg\nArchives & backups\tzip,7z",
            Native.EncodeDialogFilterGroups(options.FilterGroups(DialogKind.SaveFile)!));
    }

    /// <summary>Rejects malformed definitions, excess extensions and excess groups.</summary>
    [Fact]
    public void NamedFileFilterGroupsAreStrictAndBounded()
    {
        foreach (var json in new[]
        {
            """{"filters":[{"name":"Images","extensions":["png"],"extra":1}]}""",
            """{"filters":[{"extensions":["png"]}]}""",
            """{"filters":[{"name":"Images"}]}""",
            """{"filters":[{"name":"Images","extensions":"png"}]}"""
        })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, DesktopJson.Default.FileDialogOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"filters":[]}""", DesktopJson.Default.FolderDialogOptions));

        var valid = new FileDialogFilter { Name = "Images", Extensions = ["png", "jpg", "gif", "webp"] };
        foreach (var invalid in new[]
        {
            null!, valid with { Name = null! }, valid with { Name = " " }, valid with { Name = "A\0B" },
            valid with { Name = new string('a', 129) }, valid with { Extensions = null! },
            valid with { Extensions = [] }, valid with { Extensions = ["*.png"] }, valid with { Extensions = [null!] }
        })
        {
            var options = new FileDialogOptions { Filters = [invalid] };
            Assert.ThrowsAny<ArgumentException>(() => options.FilterGroups(DialogKind.OpenFile));
        }
        var maximumGroups = Enumerable.Repeat(valid, 16).ToArray();
        var maximum = new FileDialogOptions { Filters = maximumGroups };
        Assert.Equal(16, maximum.FilterGroups(DialogKind.SaveFile)!.Length);
        Assert.Throws<ArgumentException>(() => new FileDialogOptions { Filters = [.. maximumGroups, valid] }.FilterGroups(DialogKind.OpenFiles));
        maximumGroups[15] = valid with { Extensions = [.. valid.Extensions, "svg"] };
        Assert.Throws<ArgumentException>(() => maximum.FilterGroups(DialogKind.OpenFiles));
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
