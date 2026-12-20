using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks macOS update archives, bundle identity and the native replacement operations.</summary>
public sealed class MacBundleUpdateTests
{
    private const string BundleName = "App café.app";
    private const string BundleId = "org.sharpite.macos-update-test";

    /// <summary>A regular app archive restores its executable, metadata and stapled ticket bytes.</summary>
    [Fact]
    public async Task BundleArchivePreservesContents()
    {
        using var fixture = new Fixture();
        using var archive = Archive(FileEntry(BundleName + "/Contents/Info.plist", PropertyList()),
            FileEntry(BundleName + "/Contents/MacOS/Probe", "application"u8),
            FileEntry(BundleName + "/Contents/CodeResources", "ticket"u8));
        var bundle = await MacUpdateArchive.ExtractAsync(archive, fixture.Path, TestContext.Current.CancellationToken);
        var info = await MacUpdateBundleInfo.ReadAsync(bundle, TestContext.Current.CancellationToken);
        info.RequireRelease(BundleId, "1.1.0");
        Assert.Equal("ticket", File.ReadAllText(Path.Combine(bundle, "Contents", "CodeResources")));
        var executable = Path.Combine(bundle, "Contents", "MacOS", info.Executable);
        Assert.Equal("application", File.ReadAllText(executable));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(executable);
            Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
            Assert.False(mode.HasFlag(UnixFileMode.SetUser));
            Assert.False(mode.HasFlag(UnixFileMode.OtherWrite));
        }
    }

    /// <summary>An archive cannot write outside the declared app root.</summary>
    /// <param name="path">An invalid archive member name.</param>
    [Theory]
    [InlineData("../outside")]
    [InlineData("/tmp/outside")]
    [InlineData("First.app/../outside")]
    [InlineData("First.app/Contents/../../outside")]
    [InlineData("First.app\u005cContents\u005coutside")]
    public async Task ArchiveRejectsUnsafePaths(string path)
    {
        using var fixture = new Fixture();
        using var archive = Archive(FileEntry(path, "unexpected"u8));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MacUpdateArchive.ExtractAsync(archive, fixture.Path, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Path));
    }

    /// <summary>Archives cannot introduce ambiguous names on a case-insensitive macOS volume.</summary>
    [Fact]
    public async Task ArchiveRejectsCaseAliases()
    {
        using var fixture = new Fixture();
        using var archive = Archive(FileEntry(BundleName + "/Contents/Info.plist", PropertyList()),
            FileEntry(BundleName + "/Contents/info.plist", PropertyList()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MacUpdateArchive.ExtractAsync(archive, fixture.Path, TestContext.Current.CancellationToken));
    }

    /// <summary>Framework symlinks can point to regular files and directories within the staged bundle.</summary>
    [Fact]
    public async Task FrameworkVersionLinksSurviveExtraction()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var framework = BundleName + "/Contents/Frameworks/Example.framework/";
        using var archive = Archive(FileEntry(framework + "Versions/A/Example", "library"u8),
            Link(framework + "Versions/Current", "A"), Link(framework + "Example", "Versions/Current/Example"));
        var bundle = await MacUpdateArchive.ExtractAsync(archive, fixture.Path, TestContext.Current.CancellationToken);
        Assert.Equal("library", File.ReadAllText(Path.Combine(bundle, "Contents/Frameworks/Example.framework/Example")));
    }

    /// <summary>A symlink cannot introduce a write through itself or an escape via a second symlink.</summary>
    [Fact]
    public async Task ArchiveRejectsWritesThroughLinksAndEscapingLinkChains()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        using (var throughLink = Archive(Link(BundleName + "/Contents/alias", "Resources"),
            FileEntry(BundleName + "/Contents/alias/member", "invalid alias layout"u8),
            FileEntry(BundleName + "/Contents/Resources/member", "target"u8)))
        {
            var stage = Directory.CreateDirectory(Path.Combine(fixture.Path, "through")).FullName;
            await Assert.ThrowsAsync<InvalidDataException>(() => MacUpdateArchive.ExtractAsync(throughLink, stage, token));
            Assert.Null(new DirectoryInfo(Path.Combine(stage, BundleName, "Contents/alias")).LinkTarget);
        }
        using (var escape = Archive(FileEntry(BundleName + "/file", "safe target"u8),
            Link(BundleName + "/deep/nested/up", "../.."),
            Link(BundleName + "/deep/escape", "nested/up/../outside")))
        {
            var stage = Directory.CreateDirectory(Path.Combine(fixture.Path, "escape")).FullName;
            await Assert.ThrowsAsync<InvalidDataException>(() => MacUpdateArchive.ExtractAsync(escape, stage, token));
            Assert.Null(new FileInfo(Path.Combine(stage, BundleName, "deep/escape")).LinkTarget);
        }
    }

    /// <summary>Special device and hard link entries cannot be materialized.</summary>
    /// <param name="kind">The unsupported archive entry type.</param>
    [Theory]
    [InlineData(TarEntryType.HardLink)]
    [InlineData(TarEntryType.Fifo)]
    public async Task ArchiveRejectsSpecialFiles(TarEntryType kind)
    {
        using var fixture = new Fixture();
        var entry = new PaxTarEntry(kind, BundleName + "/Contents/special");
        if (kind == TarEntryType.HardLink) entry.LinkName = BundleName + "/Contents/original";
        using var archive = Archive(entry);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MacUpdateArchive.ExtractAsync(archive, fixture.Path, TestContext.Current.CancellationToken));
    }

    /// <summary>Bundle metadata binds the signed release to the expected app and version.</summary>
    [Fact]
    public void MetadataRejectsWrongIdentityVersionAndExecutable()
    {
        var info = MacUpdateBundleInfo.Parse(Encoding.UTF8.GetString(PropertyList()));
        Assert.Throws<InvalidDataException>(() => info.RequireRelease("org.sharpite.other", "1.1.0"));
        Assert.Throws<InvalidDataException>(() => info.RequireRelease(BundleId, "1.0.0"));
        Assert.Throws<InvalidDataException>(() => MacUpdateBundleInfo.Parse(Encoding.UTF8.GetString(PropertyList("../Probe"))));
        var duplicate = Encoding.UTF8.GetString(PropertyList()).Replace("</dict>",
            "<key>CFBundleExecutable</key><string>Other</string></dict>", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => MacUpdateBundleInfo.Parse(duplicate));
    }

    /// <summary>macOS can exchange two complete bundles and restore both paths.</summary>
    [Fact]
    public void NativeSwapExchangesBundlesInBothDirections()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var fixture = new Fixture();
        var first = Directory.CreateDirectory(Path.Combine(fixture.Path, "Installed.app")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(fixture.Path, "Staged.app")).FullName;
        File.WriteAllText(Path.Combine(first, "mark"), "old");
        File.WriteAllText(Path.Combine(second, "mark"), "new");
        MacUpdateNative.Swap(first, second);
        Assert.Equal("new", File.ReadAllText(Path.Combine(first, "mark")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(second, "mark")));
        MacUpdateNative.Swap(first, second);
        Assert.Equal("old", File.ReadAllText(Path.Combine(first, "mark")));
    }

    /// <summary>Apple's verifier accepts the original fixture and rejects its modified sealed resource.</summary>
    [Fact]
    [SupportedOSPlatform("macos")]
    public async Task NativeSignatureRequirementRejectsModifiedBundle()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var bundle = Path.Combine(fixture.Path, BundleName);
        var commands = Directory.CreateDirectory(Path.Combine(bundle, "Contents/MacOS")).FullName;
        var resources = Directory.CreateDirectory(Path.Combine(bundle, "Contents/Resources")).FullName;
        var source = Path.Combine(fixture.Path, "probe.c");
        var asset = Path.Combine(resources, "safe.txt");
        File.WriteAllBytes(Path.Combine(bundle, "Contents/Info.plist"), PropertyList());
        File.WriteAllText(source, "int main(void) { return 0; }");
        File.WriteAllText(asset, "original resource");
        await MacSystemTool.RunAsync("/usr/bin/clang", [source, "-o", Path.Combine(commands, "Probe")], token);
        await MacSystemTool.RunAsync("/usr/bin/codesign", ["--force", "--sign", "-", bundle], token);
        using var requirement = MacUpdateNative.ReadRequirement(bundle);
        MacUpdateNative.Verify(bundle, requirement);
        File.WriteAllText(asset, "changed resource");
        Assert.Throws<InvalidDataException>(() => MacUpdateNative.Verify(bundle, requirement));
    }

    private static PaxTarEntry FileEntry(string name, ReadOnlySpan<byte> bytes) =>
        new(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes.ToArray()),
            Mode = UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.SetUser | UnixFileMode.OtherWrite
        };

    private static PaxTarEntry Link(string name, string target) =>
        new(TarEntryType.SymbolicLink, name) { LinkName = target };

    private static MemoryStream Archive(params TarEntry[] entries)
    {
        var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
            foreach (var entry in entries) tar.WriteEntry(entry);
        stream.Position = 0;
        return stream;
    }

    private static byte[] PropertyList(string executable = "Probe") => Encoding.UTF8.GetBytes($"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
        <key>CFBundlePackageType</key><string>APPL</string>
        <key>CFBundleIdentifier</key><string>{BundleId}</string>
        <key>CFBundleVersion</key><string>1.1.0</string>
        <key>CFBundleShortVersionString</key><string>1.1.0</string>
        <key>CFBundleExecutable</key><string>{executable}</string>
        </dict></plist>
        """);

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("sharpite-mac-update-");
        internal string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }
}
