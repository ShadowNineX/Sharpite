using System.Text;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises opt-in store codecs and their failure boundaries.</summary>
public sealed class StoreCodecTests
{
    private static string PathForTest() => Path.Combine(Path.GetTempPath(), "sharpite-codec-" + Guid.NewGuid().ToString("N"), "store.json");
    private static JsonStore Open(string path, StoreCodec codec) => new("test", path,
        new JsonStoreOptions { Codec = codec, AutoSaveDelay = null }, _ => { }, _ => { });
    private static readonly StoreCodec Prefix = new(
        json => Encoding.UTF8.GetBytes("example:" + Convert.ToBase64String(json.Span)),
        bytes => Convert.FromBase64String(Encoding.UTF8.GetString(bytes.Span)[8..]));

    /// <summary>Existing plain JSON files with a byte order mark still load.</summary>
    [Fact]
    public void PlainReaderPreservesUtf8PreambleSupport()
    {
        var path = PathForTest();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"old":42}""", new UTF8Encoding(true));
        Assert.Equal(42, JsonStoreFile.Load(path)!["old"].GetInt32());
    }

    /// <summary>Encoded files reopen and reload through the selected codec.</summary>
    [Fact]
    public void RoundTripAndReloadPreserveValues()
    {
        var path = PathForTest();
        var store = Open(path, Prefix);
        store.Write("name", JsonElement.Parse("\"Ada\""));
        store.Save();
        Assert.StartsWith("example:", File.ReadAllText(path));
        store.Close();
        var reopened = Open(path, Prefix);
        Assert.Equal("Ada", reopened.Read("name")?.GetString());
        reopened.Write("name", JsonElement.Parse("\"unsaved\""));
        reopened.Reload(replace: true);
        Assert.Equal("Ada", reopened.Read("name")?.GetString());
        reopened.Close();
    }

    /// <summary>Codec errors and oversize output do not publish or persist a failed edit.</summary>
    [Fact]
    public void FailuresDoNotLeakOrReplacePendingState()
    {
        var path = PathForTest();
        bool fail = false, oversized = false;
        var codec = new StoreCodec(bytes => fail ? throw new Exception("secret") : oversized ? new byte[1_048_577] : bytes.ToArray(), bytes => bytes.ToArray());
        var store = Open(path, codec);
        store.Write("value", JsonElement.Parse("1"));
        fail = true;
        var error = Assert.Throws<InvalidDataException>(() => store.Write("value", JsonElement.Parse("2")));
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Equal(1, store.Read("value")?.GetInt32());
        fail = false;
        oversized = true;
        Assert.Throws<InvalidDataException>(() => store.Write("value", JsonElement.Parse("2")));
        oversized = false;
        store.Save();
        Assert.Equal("{\"value\":1}", File.ReadAllText(path));
        store.Close();
    }

    /// <summary>Invalid or oversized decoded files leave current entries intact.</summary>
    [Fact]
    public void InvalidDecodeDoesNotReplaceCurrentEntries()
    {
        var path = PathForTest();
        bool bad = false;
        var codec = new StoreCodec(bytes => bytes.ToArray(), bytes => bad ? new byte[1_048_577] : bytes.ToArray());
        var store = Open(path, codec);
        store.Write("value", JsonElement.Parse("3"));
        store.Save();
        bad = true;
        Assert.Throws<InvalidDataException>(() => store.Reload(true));
        Assert.Equal(3, store.Read("value")?.GetInt32());
        bad = false;
        store.Close();
    }

    /// <summary>Bad decoded JSON is sanitized and an oversized file never reaches application code.</summary>
    [Fact]
    public void InvalidJsonAndOversizedInputAreRejected()
    {
        var path = PathForTest();
        int calls = 0;
        var codec = new StoreCodec(bytes => bytes.ToArray(), _ => { calls++; return Encoding.UTF8.GetBytes("secret invalid json"); });
        JsonStoreFile.Save(path, "encoded"u8.ToArray());
        var error = Assert.Throws<InvalidDataException>(() => Open(path, codec).Read("value"));
        Assert.DoesNotContain("secret", error.ToString());
        File.WriteAllBytes(path, new byte[1_048_577]);
        Assert.Throws<InvalidDataException>(() => Open(path, codec).Read("value"));
        Assert.Equal(1, calls);
    }
}
