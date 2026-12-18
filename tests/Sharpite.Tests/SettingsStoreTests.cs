using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks local settings persistence and corruption handling.</summary>
public class SettingsStoreTests
{
    /// <summary>Never fall back to storing application settings in an arbitrary launch directory.</summary>
    [Fact]
    public void RejectsRelativeStorage()
    {
        Assert.Throws<DirectoryNotFoundException>(() => SettingsStore.ForPath(Path.Combine("app", "settings.json")));
    }

    /// <summary>The outer settings object counts toward the nesting limit on both write and read.</summary>
    [Fact]
    public void OverlyDeepValuePreservesPreviousFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "Sharpite-tests", Guid.NewGuid().ToString("N"), "settings.json");
        var store = SettingsStore.ForPath(path);
        store.WriteString("key", "original");
        var nested = JsonElement.Parse(new string('[', 64) + "0" + new string(']', 64));
        Assert.Throws<InvalidOperationException>(() => store.WriteJson("key", nested));
        Assert.Equal("original", store.ReadString("key"));
        store.WriteJson("boundary", nested[0]);
        Assert.Equal(1, store.ReadJson("boundary")!.Value.GetArrayLength());
    }

    /// <summary>Values survive reopening and concurrent updates.</summary>
    [Fact]
    public void PersistsAndHandlesConcurrentUpdates()
    {
        var path = Path.Combine(Path.GetTempPath(), "Sharpite-tests", Guid.NewGuid().ToString("N"), "settings.json");
        var store = SettingsStore.ForPath(path);
        Assert.False(File.Exists(path));
        Parallel.For(0, 40, i => store.WriteInt32(i.ToString(), i));
        var reopened = SettingsStore.ForPath(path);
        Assert.Equal(17, reopened.ReadInt32("17"));
        reopened.WriteString("name", "fox");
        reopened.WriteBoolean("enabled", true);
        Assert.Equal("fox", store.ReadString("name"));
        Assert.True(store.ReadBoolean("enabled"));
        Assert.True(store.Remove("name"));
        store.Clear();
        Assert.Null(store.ReadInt32("17"));
    }

    /// <summary>Invalid files are preserved even when a write is requested.</summary>
    [Fact]
    public void CorruptFileIsNotOverwritten()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Sharpite-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "settings.json");
        File.WriteAllText(path, "broken");
        var store = SettingsStore.ForPath(path);
        Assert.ThrowsAny<JsonException>(() => store.WriteInt32("key", 1));
        Assert.Equal("broken", File.ReadAllText(path));
    }

    /// <summary>The app and its service provider expose the same store.</summary>
    [Fact]
    public void StoreIsAvailableFromServices()
    {
        using var app = SharpiteApp.CreateBuilder([]).Build();
        Assert.Same(app.Settings, app.Services.GetRequiredService<SettingsStore>());
    }
}
