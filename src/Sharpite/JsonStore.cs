using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sharpite;

/// <summary>Configures a named JSON store.</summary>
public sealed record JsonStoreOptions
{
    /// <summary>Gets the values used for a new store and when resetting it.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Defaults { get; init; }
    /// <summary>Gets whether to start with defaults and overlay existing file entries on first access.</summary>
    public bool UseDefaultsOnLoad { get; init; } = true;
    /// <summary>Gets whether to start with defaults in memory even when a file exists.</summary>
    public bool StartFromDefaults { get; init; }
    /// <summary>Gets the delay after the last edit before saving. Null disables saving during the session unless requested.</summary>
    public TimeSpan? AutoSaveDelay { get; init; } = TimeSpan.FromMilliseconds(100);
    /// <summary>Gets the optional trusted codec used for file bytes. Null uses JSON directly.</summary>
    public StoreCodec? Codec { get; init; }

    internal JsonStoreOptions Snapshot()
    {
        if (AutoSaveDelay is { } delay && (delay < TimeSpan.Zero || delay.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(AutoSaveDelay), "The automatic save delay is out of range.");
        if (Defaults is null) return this;

        var snapshot = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in Defaults)
        {
            JsonStoreFile.ValidateKey(key);
            snapshot.Add(key, value.Clone());
        }
        _ = JsonStoreFile.Encode(snapshot);
        return this with { Defaults = snapshot };
    }
}

internal sealed record JsonStoreChange(string Store, Dictionary<string, JsonElement> Updated, string[] Removed);

/// <summary>Shares a named key-value store between C# and permitted local documents.</summary>
/// <remarks>Values are loaded on first use. Edits are visible immediately and saved atomically to the app's local data directory.</remarks>
public sealed class JsonStore
{
    private readonly string name;
    private readonly string path;
    private readonly JsonStoreOptions options;
    private readonly TimeProvider clock;
    private readonly Action<JsonStoreChange> changed;
    private readonly Action<Exception> saveFailed;
    private readonly Lock gate = new();
    private Dictionary<string, JsonElement>? values;
    private byte[]? pending;
    private ITimer? timer;
    private long lastEdit;
    private bool closed;

    internal JsonStore(string name, string path, JsonStoreOptions options, Action<JsonStoreChange> changed,
        Action<Exception> saveFailed, TimeProvider? clock = null)
    {
        this.name = name;
        this.path = path;
        this.options = options;
        this.changed = changed;
        this.saveFailed = saveFailed;
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Reads a JSON value, with no value returned for a missing key.</summary>
    /// <param name="key">The entry key.</param>
    /// <returns>The stored JSON value, including explicit JSON null, or null when the key is absent.</returns>
    public JsonElement? Read(string key)
    {
        JsonStoreFile.ValidateKey(key);
        lock (gate) return Current().TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>Reads an entry using source-generated JSON metadata.</summary>
    /// <typeparam name="T">The entry type.</typeparam>
    /// <param name="key">The entry key.</param>
    /// <param name="typeInfo">The entry's JSON metadata.</param>
    /// <returns>The deserialized value, or default when the key is absent.</returns>
    public T? Read<T>(string key, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return Read(key) is { } value ? value.Deserialize(typeInfo) : default;
    }

    /// <summary>Writes an entry that can be shared with permitted local documents.</summary>
    /// <param name="key">The entry key.</param>
    /// <param name="value">The JSON value to store.</param>
    public void Write(string key, JsonElement value)
    {
        JsonStoreFile.ValidateKey(key);
        lock (gate)
        {
            var next = new Dictionary<string, JsonElement>(Current(), StringComparer.Ordinal) { [key] = value.Clone() };
            Edit(next);
        }
    }

    /// <summary>Writes an entry using source-generated JSON metadata.</summary>
    /// <typeparam name="T">The entry type.</typeparam>
    /// <param name="key">The entry key.</param>
    /// <param name="value">The value to store.</param>
    /// <param name="typeInfo">The entry's JSON metadata.</param>
    public void Write<T>(string key, T value, JsonTypeInfo<T> typeInfo) => Write(key, JsonSerializer.SerializeToElement(value, typeInfo));

    /// <summary>Removes an entry.</summary>
    /// <param name="key">The entry key.</param>
    /// <returns>Whether an entry was removed.</returns>
    public bool Remove(string key)
    {
        JsonStoreFile.ValidateKey(key);
        lock (gate)
        {
            var next = new Dictionary<string, JsonElement>(Current(), StringComparer.Ordinal);
            if (!next.Remove(key)) return false;
            Edit(next);
            return true;
        }
    }

    /// <summary>Returns a copy of the entries at the time of the call.</summary>
    /// <returns>A snapshot of the store.</returns>
    public IReadOnlyDictionary<string, JsonElement> Entries()
    {
        lock (gate) return new Dictionary<string, JsonElement>(Current(), StringComparer.Ordinal);
    }

    /// <summary>Removes all entries.</summary>
    public void Clear()
    {
        lock (gate) Edit(new(StringComparer.Ordinal));
    }

    /// <summary>Replaces all current entries with the configured defaults.</summary>
    public void Reset()
    {
        lock (gate) Edit(Defaults());
    }

    /// <summary>Writes the current entries to disk and cancels any pending automatic write.</summary>
    public void Save()
    {
        lock (gate)
        {
            var current = Current();
            Persist(pending ?? JsonStoreFile.Encode(current, options.Codec));
        }
    }

    /// <summary>Loads the latest file contents without emitting edit notifications.</summary>
    /// <param name="replace">True to replace the in-memory entries with the exact contents on disk. Otherwise, disk entries overlay current values.</param>
    public void Reload(bool replace = false)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var disk = JsonStoreFile.Load(path, options.Codec);
            var next = disk ?? new(StringComparer.Ordinal);
            if (!replace)
                next = values is { } current ? Merge(new(current, StringComparer.Ordinal), disk) : Initial(disk);
            var encoded = JsonStoreFile.Encode(next, options.Codec);
            values = next;
            if (replace) pending = null;
            else if (pending is not null) pending = encoded;
        }
    }

    private Dictionary<string, JsonElement> Current()
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (values is not null) return values;
        var next = options.StartFromDefaults ? Defaults() : Initial(JsonStoreFile.Load(path, options.Codec));
        _ = JsonStoreFile.Encode(next);
        return values = next;
    }

    private Dictionary<string, JsonElement> Defaults() => options.Defaults is { } pairs
        ? new(pairs, StringComparer.Ordinal)
        : new(StringComparer.Ordinal);

    private Dictionary<string, JsonElement> Initial(Dictionary<string, JsonElement>? disk) =>
        disk is not null && !options.UseDefaultsOnLoad ? disk : Merge(Defaults(), disk);

    private static Dictionary<string, JsonElement> Merge(Dictionary<string, JsonElement> next, Dictionary<string, JsonElement>? disk)
    {
        if (disk is not null)
            foreach (var (key, value) in disk) next[key] = value;
        return next;
    }

    private void Edit(Dictionary<string, JsonElement> next)
    {
        var current = Current();
        var updated = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in next)
            if (!current.TryGetValue(key, out var previous) || !JsonElement.DeepEquals(previous, value)) updated.Add(key, value);
        var removed = current.Keys.Where(key => !next.ContainsKey(key)).ToArray();
        if (updated.Count == 0 && removed.Length == 0) return;

        pending = JsonStoreFile.Encode(next, options.Codec);
        values = next;
        if (options.AutoSaveDelay is { } delay)
        {
            lastEdit = clock.GetTimestamp();
            timer ??= clock.CreateTimer(_ => AutoSave(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        changed(new(name, updated, removed));
    }

    private void Persist(byte[] bytes)
    {
        JsonStoreFile.Save(path, bytes);
        pending = null;
    }

    private void AutoSave()
    {
        try
        {
            lock (gate)
            {
                if (closed || pending is null || options.AutoSaveDelay is not { } delay) return;
                // A timer callback may already be queued when a new edit delays the write.
                var remaining = delay - clock.GetElapsedTime(lastEdit);
                if (remaining > TimeSpan.Zero) timer!.Change(remaining, Timeout.InfiniteTimeSpan);
                else Persist(pending);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { saveFailed(ex); }
    }

    internal void Close()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            timer?.Dispose();
            if (pending is not null) Persist(pending);
        }
    }
}
