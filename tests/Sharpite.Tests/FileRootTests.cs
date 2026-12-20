using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises filesystem path validation and atomic write behavior.</summary>
public sealed class FileRootTests
{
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
