using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the opt-in document activation filter and the native launch queue.</summary>
public sealed class FileActivationTests
{
    /// <summary>Recognizes full local paths or file URLs for registered extensions and preserves launch arguments.</summary>
    [Fact]
    public void InitialFilesRecognizeLocalPathsAndFileUrls()
    {
        string absolute = Path.GetFullPath("Open #1.SPDOC");
        string fromUrl = Path.GetFullPath("Open from URL #2.spdoc");
        string url = new Uri(fromUrl).AbsoluteUri;
        string[] args = ["--launch", absolute, url, url + "#fragment", "relative.spdoc",
            "https://example.invalid/remote.spdoc", "file://example.invalid/remote.spdoc",
            Path.ChangeExtension(absolute, ".txt"), Path.GetFullPath("file.spdoc") + "\0.spdoc"];
        using var app = SharpiteApp.CreateBuilder(args).HandleFileExtension("spdoc").Build();
        Assert.Equal([absolute, fromUrl], app.GetInitialFiles());
        Assert.Equal(args, app.GetInitialArguments());
        using var other = SharpiteApp.CreateBuilder(args).Build();
        Assert.Empty(other.GetInitialFiles());
        Assert.Throws<ArgumentException>(() => SharpiteApp.CreateBuilder().HandleFileExtension("*.spdoc"));
    }

    /// <summary>Native startup notifications do not duplicate documents already supplied in argv.</summary>
    [Fact]
    public void RepeatedNativeOpensDoNotDuplicateStartupArguments()
    {
        var first = Path.GetFullPath("Cold open #1.spdoc");
        var second = Path.GetFullPath("Native #2.spdoc");
        using var app = SharpiteApp.CreateBuilder([first, first]).HandleFileExtension("spdoc").Build();
        foreach (var path in new[] { first, second, first, second })
            Assert.Equal(1, app.HandleEvent(0, 21, new Uri(path).AbsoluteUri, ""));
        Assert.Equal([first, first, second], app.GetInitialFiles());
        Assert.Equal([first, first], app.GetInitialArguments());
    }

    /// <summary>Recognized native file opens received before readiness are available to the first window.</summary>
    [Fact]
    public void NativeFileOpensEnterTheInitialSnapshot()
    {
        string document = Path.GetFullPath("Native open.spdoc");
        using var app = SharpiteApp.CreateBuilder().HandleFileExtension("spdoc").DeepLink("example").Build();
        Assert.Equal(0, app.HandleEvent(0, 21, "file://example.invalid/remote.spdoc", ""));
        Assert.Equal(1, app.HandleEvent(0, 21, new Uri(document).AbsoluteUri, ""));
        Assert.Equal(1, app.HandleEvent(0, 21, "example://open/test", ""));
        Assert.Equal([document], app.GetInitialFiles());
        Assert.Equal(["example://open/test"], app.GetInitialDeepLinks());
    }
}
