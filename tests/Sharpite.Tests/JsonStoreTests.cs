using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Verifies named store persistence, transaction boundaries and document isolation.</summary>
public sealed class JsonStoreTests
{
    /// <summary>Defaults and buffered edits stay in memory until a save or a graceful close.</summary>
    [Fact]
    public void ShutdownSavesPendingEditsAndResetReportsOnlyChanges()
    {
        var path = StorePath();
        var changes = new List<JsonStoreChange>();
        var options = new JsonStoreOptions { Defaults = new Dictionary<string, JsonElement> { ["theme"] = JsonElement.Parse("\"light\"") }, AutoSaveDelay = null };
        var store = Create(path, options, changes);
        Assert.Equal("light", store.Read("theme")?.GetString());
        Assert.False(File.Exists(path));

        store.Write("theme", JsonElement.Parse("\"dark\""));
        store.Write("extra", JsonElement.Parse("null"));
        store.Write("extra", JsonElement.Parse("null"));
        Assert.Equal(JsonValueKind.Null, store.Read("extra")?.ValueKind);
        Assert.Null(store.Read("missing"));
        Assert.Equal(2, changes.Count);
        Assert.False(File.Exists(path));
        store.Close();

        var reopened = Create(path, options, changes);
        Assert.Equal("dark", reopened.Read("theme")?.GetString());
        reopened.Reset();
        Assert.Equal(["extra"], changes[^1].Removed);
        Assert.Equal("light", changes[^1].Updated["theme"].GetString());
        reopened.Save();
        reopened.Close();
        var saved = Assert.IsType<Dictionary<string, JsonElement>>(JsonStoreFile.Load(path));
        Assert.Equal("light", Assert.Single(saved).Value.GetString());
    }

    /// <summary>Apps can choose either exact file contents or fresh defaults on the first read.</summary>
    [Fact]
    public void FirstLoadOptionsPreserveFileUntilAnEditIsSaved()
    {
        var path = StorePath();
        JsonStoreFile.Save(path, """{"persisted":10}"""u8.ToArray());
        var defaults = new Dictionary<string, JsonElement> { ["initial"] = JsonElement.Parse("2") };
        var exact = Create(path, new() { Defaults = defaults, UseDefaultsOnLoad = false }, []);
        Assert.Equal("persisted", Assert.Single(exact.Entries()).Key);
        exact.Close();

        var fresh = Create(path, new() { Defaults = defaults, StartFromDefaults = true }, []);
        Assert.Equal("initial", Assert.Single(fresh.Entries()).Key);
        fresh.Close();
        Assert.Equal("""{"persisted":10}""", File.ReadAllText(path));
    }

    /// <summary>Reload modes keep or discard buffered edits and retain state when the source file is invalid.</summary>
    [Fact]
    public void ReloadReplacesOrMergesWithoutEmittingChanges()
    {
        var path = StorePath();
        var events = new List<JsonStoreChange>();
        var store = Create(path, new() { AutoSaveDelay = null }, events);
        store.Write("old", JsonElement.Parse("true"));
        store.Save();
        store.Write("unsaved", JsonElement.Parse("7"));
        File.WriteAllText(path, """{"new":10}""");
        store.Reload();
        Assert.Equal(3, store.Entries().Count);

        File.WriteAllText(path, "broken");
        Assert.ThrowsAny<JsonException>(() => store.Reload(replace: true));
        Assert.Equal(3, store.Entries().Count);
        File.WriteAllText(path, """{"new":10}""");
        store.Reload(replace: true);
        Assert.Equal("new", Assert.Single(store.Entries()).Key);
        Assert.Equal(2, events.Count);
        store.Close();
        Assert.Equal("""{"new":10}""", File.ReadAllText(path));
    }

    /// <summary>A queued autosave callback honors subsequent edits and a completed explicit save.</summary>
    [Fact]
    public void AutoSaveDebouncesEditsAndDoesNotRepeatManualSave()
    {
        var path = StorePath();
        var clock = new StoreClock();
        var store = Create(path, new(), [], clock);
        store.Write("count", JsonElement.Parse("1"));
        clock.Advance(80);
        store.Write("count", JsonElement.Parse("2"));
        clock.Advance(20);
        clock.Fire();
        Assert.False(File.Exists(path));
        clock.Advance(80);
        clock.Fire();
        Assert.Equal("""{"count":2}""", File.ReadAllText(path));

        store.Write("count", JsonElement.Parse("3"));
        store.Save();
        File.WriteAllText(path, """{"count":4}""");
        clock.Advance(100);
        clock.Fire();
        store.Close();
        Assert.Equal("""{"count":4}""", File.ReadAllText(path));
    }

    /// <summary>Rejects excess encoded data before publishing a change or discarding a valid pending edit.</summary>
    [Fact]
    public void OversizeEditPreservesMemoryAndPendingSave()
    {
        var path = StorePath();
        var events = new List<JsonStoreChange>();
        var store = Create(path, new() { AutoSaveDelay = null }, events);
        store.Write("key", JsonElement.Parse("42"));
        var tooLarge = JsonSerializer.SerializeToElement(new string('x', 1024 * 1024), SettingsJsonContext.Default.String);
        Assert.Throws<InvalidDataException>(() => store.Write("key", tooLarge));
        Assert.Equal(42, store.Read("key")?.GetInt32());
        Assert.Single(events);
        store.Close();
        Assert.Equal("""{"key":42}""", File.ReadAllText(path));
    }

    /// <summary>Reopening the same name shares the original configuration and separates distinct names.</summary>
    [Fact]
    public void AppSharesNamedStoresAndSnapshotsDefaults()
    {
        var defaults = new Dictionary<string, JsonElement> { ["count"] = JsonElement.Parse("1") };
        var builder = SharpiteApp.CreateBuilder([]).Identity("org.sharpite.tests." + Guid.NewGuid().ToString("N"), "Store probe")
            .AddStore("editor", new() { Defaults = defaults });
        defaults["count"] = JsonElement.Parse("5");
        using var app = builder.Build();
        Assert.Equal(1, app.GetStore("editor").Read("count")?.GetInt32());
        Assert.Same(app.GetStore("editor"), app.OpenStore("editor", new() { Defaults = defaults }));
        Assert.NotSame(app.GetStore("editor"), app.OpenStore("catalog"));
        Assert.Null(app.GetStore("catalog").Read("count"));
        Assert.Throws<ArgumentException>(() => app.OpenStore("../editor"));
        Assert.Throws<ArgumentException>(() => app.OpenStore("Editor"));
    }

    /// <summary>Change payloads reach only local subscribers with a read grant for that exact store.</summary>
    /// <param name="access">The window's grant for the shared store.</param>
    /// <param name="observes">Whether the window can receive shared updates.</param>
    [Theory]
    [InlineData(JsonStoreAccess.Read, true)]
    [InlineData(JsonStoreAccess.Write, false)]
    public async Task StoreEventsRequireReadAccessForTheirNamedResource(JsonStoreAccess access, bool observes)
    {
        await using var app = SharpiteApp.CreateBuilder([]).AddStore("shared").AddStore("private").Build();
        var window = new Window(app, 1, new WindowOptions("local").AllowStore("shared", access), null, null);
        var messages = new List<Envelope>();
        const string route = "desktop:stores.changed";
        var sender = new Document(app.Services, app.Exports, null, "local", _ => { },
            json => messages.Add(JsonSerializer.Deserialize(json, BridgeJson.Default.Envelope)!), owner: window);
        try
        {
            sender.Receive(new("subscribe", route));
            Assert.Equal(observes, sender.Observes(route));
            var updated = new Dictionary<string, JsonElement> { ["key"] = JsonElement.Parse("null") };
            sender.DesktopEvent(route, new JsonStoreChange("private", updated, []));
            Assert.Empty(messages);
            sender.DesktopEvent(route, new JsonStoreChange("shared", updated, ["old"]));
            if (observes)
            {
                var delivered = Assert.Single(messages).Data!.Value;
                Assert.Equal("shared", delivered.GetProperty("store").GetString());
                Assert.Equal(JsonValueKind.Null, delivered.GetProperty("updated").GetProperty("key").ValueKind);
                Assert.Equal("old", delivered.GetProperty("removed")[0].GetString());
            }
            else Assert.Empty(messages);
        }
        finally { await sender.EndAsync(); }
    }

    private static string StorePath() => Path.Combine(Path.GetTempPath(), "Sharpite-tests", Guid.NewGuid().ToString("N"), "store.json");

    private static JsonStore Create(string path, JsonStoreOptions options, List<JsonStoreChange> changes, TimeProvider? clock = null) =>
        new("preferences", path, options.Snapshot(), changes.Add, error => throw error, clock);

    private sealed class StoreClock : TimeProvider
    {
        private Action? callback;
        private long elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => elapsed;
        internal void Advance(int milliseconds) => elapsed += TimeSpan.FromMilliseconds(milliseconds).Ticks;
        internal void Fire() => callback!();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            this.callback = () => callback(state);
            return new IdleTimer();
        }
    }

    private sealed class IdleTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
