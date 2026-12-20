namespace Sharpite;

/// <summary>Controls a local document's access to a named JSON store.</summary>
[Flags]
public enum JsonStoreAccess
{
    /// <summary>Read entries and receive change notifications.</summary>
    Read = 1,
    /// <summary>Edit, save and reload the store.</summary>
    Write = 2,
    /// <summary>Read, observe and modify the store.</summary>
    ReadWrite = Read | Write
}

public sealed partial class SharpiteBuilder
{
    internal readonly Dictionary<string, JsonStoreOptions> StoreDefinitions = new(StringComparer.Ordinal);

    /// <summary>Registers a lazily loaded JSON store in the application's local data directory.</summary>
    /// <param name="name">A unique name of up to 64 lowercase ASCII letters, digits or hyphens, beginning with a letter or digit.</param>
    /// <param name="options">Defaults and save behavior for this store.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder AddStore(string name, JsonStoreOptions? options = null)
    {
        ValidateStoreName(name);
        StoreDefinitions.Add(name, (options ?? new()).Snapshot());
        return this;
    }

    internal static void ValidateStoreName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Length > 64 || name[0] == '-' || name.Any(ch => ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new ArgumentException("Supply a lowercase store name beginning with a letter or digit.", nameof(name));
    }
}

public sealed partial class WindowOptions
{
    internal readonly Dictionary<string, JsonStoreAccess> StoreGrants = new(StringComparer.Ordinal);

    /// <summary>Grants the local document access to a named store. Repeated grants accumulate.</summary>
    /// <param name="name">A name registered through <see cref="SharpiteBuilder.AddStore"/>.</param>
    /// <param name="access">Whether the document can read, observe or modify the store.</param>
    /// <returns>These options.</returns>
    public WindowOptions AllowStore(string name, JsonStoreAccess access = JsonStoreAccess.ReadWrite)
    {
        SharpiteBuilder.ValidateStoreName(name);
        if (access is not (JsonStoreAccess.Read or JsonStoreAccess.Write or JsonStoreAccess.ReadWrite))
            throw new ArgumentOutOfRangeException(nameof(access));
        StoreGrants[name] = StoreGrants.GetValueOrDefault(name) | access;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    private readonly Dictionary<string, JsonStore> stores;
    private readonly Lock storeGate = new();
    private bool storesClosed;

    /// <summary>Returns the shared instance of a registered named store.</summary>
    /// <param name="name">The registered store name.</param>
    /// <returns>The store for use by this application's services.</returns>
    /// <exception cref="KeyNotFoundException">No store has this name.</exception>
    public JsonStore GetStore(string name)
    {
        lock (storeGate)
        {
            ObjectDisposedException.ThrowIf(storesClosed, this);
            return stores[name];
        }
    }

    /// <summary>Registers a named store on demand, or retrieves the existing registered instance.</summary>
    /// <param name="name">A unique name of up to 64 lowercase ASCII letters, digits or hyphens, beginning with a letter or digit.</param>
    /// <param name="options">Options used on the first registration.</param>
    /// <returns>The shared store for this name.</returns>
    public JsonStore OpenStore(string name, JsonStoreOptions? options = null)
    {
        SharpiteBuilder.ValidateStoreName(name);
        lock (storeGate)
        {
            ObjectDisposedException.ThrowIf(storesClosed, this);
            if (stores.TryGetValue(name, out var store)) return store;
            store = CreateStore(name, (options ?? new()).Snapshot());
            stores.Add(name, store);
            return store;
        }
    }

    internal JsonStore? FindStore(string name)
    {
        lock (storeGate) return storesClosed ? null : stores.GetValueOrDefault(name);
    }

    private Dictionary<string, JsonStore> CreateStores(SharpiteBuilder builder)
    {
        var result = new Dictionary<string, JsonStore>(StringComparer.Ordinal);
        foreach (var (name, options) in builder.StoreDefinitions)
            result.Add(name, CreateStore(name, options));
        return result;
    }

    private JsonStore CreateStore(string name, JsonStoreOptions options)
    {
        var path = Path.Combine(SettingsStore.AppDirectory(Info.Id), "stores", $"store-{name}.json");
        return new(name, path, options, change => Post(() => Broadcast("stores.changed", change)),
            error => Report(new("store.save", error.Message, Exception: error)));
    }

    private void CloseStores()
    {
        JsonStore[] closing;
        lock (storeGate)
        {
            storesClosed = true;
            closing = stores.Values.ToArray();
        }
        List<Exception>? failures = null;
        foreach (var store in closing)
        {
            try { store.Close(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Report(new("store.save", ex.Message, Exception: ex));
                (failures ??= []).Add(ex);
            }
        }
        if (failures is not null) throw new AggregateException("Could not save all named stores.", failures);
    }
}

internal sealed class StoreAccessException : Exception;
