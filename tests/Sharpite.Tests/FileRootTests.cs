using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises filesystem path validation and atomic write behavior.</summary>
public sealed class FileRootTests
{
    /// <summary>Reports metadata for scoped files and directories and rejects links.</summary>
    [Fact]
    public void StatAndListReportScopedMetadata()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-metadata-").FullName;
        try
        {
            var file = Path.Combine(directory, "file.txt");
            File.WriteAllText(file, "hello");
            Directory.CreateDirectory(Path.Combine(directory, "sub"));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead);
            var root = new FileRoot(DesktopOpener.ConfiguredPath(DesktopOpener.Normalize(directory)));
            var stat = Assert.IsType<FileRootEntry>(FileRoot.Stat(root.Resolve("file.txt")));
            Assert.Equal("file", stat.Kind);
            Assert.Equal(5, stat.Size);
            Assert.NotNull(stat.Accessed);
            Assert.NotNull(stat.ReadOnly);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal((int)UnixFileMode.UserRead, stat.UnixMode);
                Assert.True(stat.ReadOnly);
            }
            else Assert.Null(stat.UnixMode);
            if (OperatingSystem.IsLinux()) Assert.Null(stat.Created);
            var folder = Assert.IsType<FileRootEntry>(FileRoot.Stat(root.Resolve("sub")));
            Assert.Equal("directory", folder.Kind);
            Assert.Equal(0, folder.Size);
            var listed = FileRoot.List(root.Resolve("", allowRoot: true), CancellationToken.None);
            Assert.Equal(stat.UnixMode, Assert.Single(listed, item => item.Name == "file.txt").UnixMode);
            if (!OperatingSystem.IsWindows())
            {
                File.CreateSymbolicLink(Path.Combine(directory, "link"), file);
                Assert.Throws<FileRootAccessException>(() => root.Resolve("link"));
                Assert.DoesNotContain(FileRoot.List(root.Resolve("", allowRoot: true), CancellationToken.None), item => item.Name == "link");
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Rejects absolute, ambiguous and reserved file paths before any I/O.</summary>
    [Theory]
    [InlineData("../outside")]
    [InlineData("nested/../outside")]
    [InlineData("/absolute")]
    [InlineData("C:/absolute")]
    [InlineData("nested\\outside")]
    [InlineData("nested//empty-component")]
    [InlineData("nested/.SHARPITE-FILE-staging")]
    [InlineData("nested/")]
    public void RejectsUnscopedNames(string path) => Assert.Throws<FileRootAccessException>(() => FileRoot.RelativeParts(path, allowRoot: true));

    /// <summary>Refused creates and cancelled replacements leave the existing file intact.</summary>
    [Fact]
    public async Task WritesPreserveExistingDataOnRefusalAndCancellation()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-files-").FullName;
        try
        {
            var root = new FileRoot(DesktopOpener.ConfiguredPath(DesktopOpener.Normalize(directory)));
            var token = TestContext.Current.CancellationToken;
            var relative = "document.txt";
            await FileRoot.Write(root.Resolve(relative), "first"u8.ToArray(), FileWriteMode.Create, token);
            var existing = root.Resolve(relative);
            await Assert.ThrowsAsync<IOException>(() => FileRoot.Write(existing, "refused"u8.ToArray(), FileWriteMode.Create, token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                FileRoot.Write(existing, "cancelled"u8.ToArray(), FileWriteMode.Replace, new CancellationToken(canceled: true)));
            Assert.Equal("first", File.ReadAllText(existing.Absolute));
            await FileRoot.Write(existing, " second"u8.ToArray(), FileWriteMode.Append, token);
            Assert.Equal("first second", File.ReadAllText(existing.Absolute));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
