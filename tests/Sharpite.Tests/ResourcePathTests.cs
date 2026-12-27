using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the trusted packaged-resource path contract without starting a native host.</summary>
public sealed class ResourcePathTests
{
    /// <summary>Returns the same absolute root from the public path model and resolver.</summary>
    [Fact]
    public void ResourceDirectoryIsAbsoluteAndStable()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        Assert.True(Path.IsPathFullyQualified(app.Paths.Resource));
        Assert.Equal(Path.TrimEndingDirectorySeparator(app.Paths.Resource),
            Path.TrimEndingDirectorySeparator(ResourcePaths.Directory));
    }

    /// <summary>Uses the resource directory beside the bundle executable directory.</summary>
    [Fact]
    public void MacBundleResourcesAreSiblingToMacOsDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "Example.app", "Contents", "MacOS");
        Assert.Equal(Path.Combine(Path.GetTempPath(), "Example.app", "Contents", "Resources"),
            ResourcePaths.GetDirectory(root, macos: true));
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            ResourcePaths.GetDirectory(root, macos: false));
    }

    /// <summary>Retains the base directory for a standalone macOS apphost.</summary>
    [Fact]
    public void StandaloneMacHostDoesNotUseAnUnrelatedContentsDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "Example", "Contents", "MacOS");
        Assert.Equal(Path.GetFullPath(root), ResourcePaths.GetDirectory(root, macos: true));
    }

    /// <summary>Normalizes an app-relative path within the packaged root.</summary>
    [Theory]
    [InlineData("assets/icon.png")]
    [InlineData("./assets/icon.png")]
    [InlineData("assets/../icon.png")]
    public void ResolvesOnlyWithinResourceDirectory(string relative)
    {
        var expected = Path.GetFullPath(Path.Combine(ResourcePaths.Directory, relative));
        using var app = SharpiteApp.CreateBuilder().Build();
        Assert.Equal(expected, app.ResolveResource(relative));
    }

    /// <summary>Rejects absolute, escaping and malformed resource paths.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("../outside")]
    [InlineData("../../outside")]
    [InlineData("/absolute")]
    [InlineData("a\0b")]
    public void RejectsPathsOutsideResourceDirectory(string relative) =>
        Assert.ThrowsAny<ArgumentException>(() => ResourcePaths.Resolve(relative));
}
