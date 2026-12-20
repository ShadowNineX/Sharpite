using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises LaunchAgent serialization and ownership using only disposable paths.</summary>
public sealed class MacStartupTests
{
    /// <summary>A login entry preserves the executable and every argument as separate property-list strings.</summary>
    [Fact]
    public void WritesAquaLaunchAgentWithExactArguments()
    {
        using var fixture = new Fixture();
        string[] arguments = ["--startup", "", "two words", "a\tb\r\nc\nd", "quoted \" & < > \\ $HOME", "日本語"];
        Assert.False(fixture.Set(-1));
        Assert.False(fixture.Set(0));
        Assert.False(Directory.Exists(fixture.Directory));
        Assert.True(fixture.Set(1, arguments));

        var properties = ReadProperties(fixture.Entry);
        Assert.Equal(MacStartup.Label(Fixture.AppId), properties["Label"].Value);
        Assert.Equal(Fixture.BundleId, properties["AssociatedBundleIdentifiers"].Value);
        Assert.Equal("Aqua", properties["LimitLoadToSessionType"].Value);
        Assert.Equal("true", properties["RunAtLoad"].Name.LocalName);
        Assert.Equal(new[] { fixture.Executable }.Concat(arguments), properties["ProgramArguments"].Elements().Select(item => item.Value));
        Assert.False(properties.ContainsKey("KeepAlive"));
        Assert.Equal(fixture.Entry, Assert.Single(Directory.GetFiles(fixture.Directory)));
    }

    /// <summary>Cooperative concurrent writes converge, and a later enable refreshes only the owned entry.</summary>
    [Fact]
    public async Task RepeatedEnableCanUpdateArgumentsAndDisableIsIdempotent()
    {
        using var fixture = new Fixture();
        var cancellation = TestContext.Current.CancellationToken;
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => fixture.Set(1, "initial"), cancellation)));
        Assert.All(results, enabled => Assert.True(enabled));
        Assert.True(fixture.Set(-1, "different"));
        Assert.True(fixture.Set(1, "updated", "other & value"));
        Assert.Equal(new[] { fixture.Executable, "updated", "other & value" },
            ReadProperties(fixture.Entry)["ProgramArguments"].Elements().Select(item => item.Value));
        Assert.Equal(fixture.Entry, Assert.Single(Directory.GetFiles(fixture.Directory)));
        Assert.False(fixture.Set(0, "configured later"));
        Assert.False(fixture.Set(0));
        Assert.False(fixture.Set(-1));
        Assert.Empty(Directory.GetFiles(fixture.Directory));
    }

    /// <summary>Entries for a different install path or with modified arguments remain untouched.</summary>
    [Fact]
    public void PreservesForeignAndTamperedEntries()
    {
        using var fixture = new Fixture();
        Assert.True(fixture.Set(1, "initial"));
        var original = File.ReadAllText(fixture.Entry);
        var other = fixture.CreateApplication("Other Install");
        Assert.Throws<InvalidOperationException>(() => MacStartup.Set(fixture.Directory, Fixture.AppId, other, 1, []));
        Assert.Throws<InvalidOperationException>(() => MacStartup.Set(fixture.Directory, Fixture.AppId, other, 0, []));
        Assert.Equal(original, File.ReadAllText(fixture.Entry));

        var modified = original.Replace(">initial<", ">changed<", StringComparison.Ordinal);
        Assert.NotEqual(original, modified);
        File.WriteAllText(fixture.Entry, modified);
        foreach (var mode in new[] { -1, 0, 1 })
            Assert.Throws<InvalidOperationException>(() => fixture.Set(mode));
        Assert.Equal(modified, File.ReadAllText(fixture.Entry));
    }

    /// <summary>A linked entry and a linked LaunchAgents directory are both rejected.</summary>
    [Fact]
    public void RejectsLinkedEntryAndDirectory()
    {
        using var fixture = new Fixture();
        Assert.True(fixture.Set(1));
        var original = File.ReadAllText(fixture.Entry);
        var foreign = Path.Combine(fixture.Root, "unrelated.plist");
        File.Move(fixture.Entry, foreign);
        try { File.CreateSymbolicLink(fixture.Entry, foreign); }
        catch (UnauthorizedAccessException) { Assert.Skip("Symbolic link creation is unavailable on this system."); }
        catch (IOException) when (OperatingSystem.IsWindows()) { Assert.Skip("Symbolic link privileges are unavailable."); }
        Assert.Throws<InvalidOperationException>(() => fixture.Set(1));
        Assert.Throws<InvalidOperationException>(() => fixture.Set(0));
        Assert.Equal(original, File.ReadAllText(foreign));
        Assert.NotNull(new FileInfo(fixture.Entry).LinkTarget);

        var alternate = Path.Combine(fixture.Root, "Alternate");
        Directory.CreateDirectory(alternate);
        var link = Path.Combine(alternate, "LaunchAgents");
        Directory.CreateSymbolicLink(link, fixture.Directory);
        Assert.Throws<InvalidOperationException>(() =>
            MacStartup.Set(link, Fixture.AppId, fixture.Executable, 1, []));
        Assert.Equal(original, File.ReadAllText(foreign));
    }

    /// <summary>A missing bundle identifier falls back to the app ID, while an invalid executable is rejected.</summary>
    [Fact]
    public void UsesTheAppIdFallbackAndRequiresTheDeclaredApphost()
    {
        using var fixture = new Fixture();
        var fallback = fixture.CreateApplication("Fallback", includeBundleId: false);
        Assert.True(MacStartup.Set(fixture.Directory, Fixture.AppId, fallback, 1, []));
        Assert.Equal(Fixture.AppId, ReadProperties(fixture.Entry)["AssociatedBundleIdentifiers"].Value);
        Assert.False(MacStartup.Set(fixture.Directory, Fixture.AppId, fallback, 0, []));

        var wrong = Path.Combine(Path.GetDirectoryName(fallback)!, "Wrong");
        File.WriteAllText(wrong, "");
        Assert.Throws<PlatformNotSupportedException>(() => MacStartup.Set(fixture.Directory, Fixture.AppId, wrong, 1, []));
        Assert.Empty(Directory.GetFiles(fixture.Directory));
    }

    private static Dictionary<string, XElement> ReadProperties(string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        var items = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root!.Element("dict")!.Elements().ToArray();
        return Enumerable.Range(0, items.Length / 2)
            .ToDictionary(index => items[2 * index].Value, index => items[2 * index + 1], StringComparer.Ordinal);
    }

    private sealed class Fixture : IDisposable
    {
        internal const string AppId = "org.sharpite.tests.startup";
        internal const string BundleId = "com.exact.Bundle";
        private readonly DirectoryInfo root = System.IO.Directory.CreateTempSubdirectory("sharpite-mac-startup-");
        internal string Root => root.FullName;
        internal string Directory => MacStartup.LaunchAgentsDirectory(Root);
        internal string Entry => Path.Combine(Directory, MacStartup.Label(AppId) + ".plist");
        internal string Executable { get; }
        internal Fixture() => Executable = CreateApplication("Example & Tools");
        internal bool Set(int mode, params string[] arguments) => MacStartup.Set(Directory, AppId, Executable, mode, arguments);

        internal string CreateApplication(string name, bool includeBundleId = true)
        {
            var contents = Path.Combine(Root, name + ".app", "Contents");
            var commands = System.IO.Directory.CreateDirectory(Path.Combine(contents, "MacOS"));
            const string apphost = "Example Tool";
            var path = Path.Combine(commands.FullName, apphost);
            File.WriteAllText(path, "disposable apphost fixture");
            var dict = new XElement("dict", new XElement("key", "CFBundlePackageType"), new XElement("string", "APPL"),
                new XElement("key", "CFBundleExecutable"), new XElement("string", apphost));
            if (includeBundleId) dict.Add(new XElement("key", "CFBundleIdentifier"), new XElement("string", BundleId));
            new XDocument(new XElement("plist", new XAttribute("version", "1.0"), dict))
                .Save(Path.Combine(contents, "Info.plist"));
            return path;
        }

        public void Dispose() => root.Delete(true);
    }
}
