namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal readonly Dictionary<string, (Action Pressed, Action? Released)> Shortcuts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registers a global shortcut on startup. Registration fails if unavailable or already taken.</summary>
    public SharpiteBuilder GlobalShortcut(string accelerator, Action pressed) => GlobalShortcut(accelerator, pressed, null);

    /// <summary>Registers a global shortcut on startup with callbacks for press and release.</summary>
    public SharpiteBuilder GlobalShortcut(string accelerator, Action pressed, Action? released)
    {
        ArgumentNullException.ThrowIfNull(pressed);
        Accelerator.Parse(accelerator);
        Shortcuts.Add(accelerator, (pressed, released));
        return this;
    }
}

public sealed partial class SharpiteApp
{
    internal const int MaxShortcuts = 128;
    private sealed record Shortcut(string Name, Accelerator Key, Action Pressed, Action? Released, Document? Owner);
    private readonly Dictionary<int, Shortcut> shortcuts = [];
    private int nextShortcut;

    /// <summary>Registers a system-wide shortcut for this app until released or the event loop stops.</summary>
    public Task RegisterGlobalShortcutAsync(string accelerator, Action pressed) =>
        RegisterGlobalShortcutAsync(accelerator, pressed, null);

    /// <summary>Registers a system-wide shortcut with callbacks for press and release.</summary>
    public Task RegisterGlobalShortcutAsync(string accelerator, Action pressed, Action? released) =>
        DispatchAsync(() => RegisterShortcut(accelerator, pressed, null, released));

    /// <summary>Registers a group of app-owned shortcuts and passes each triggered accelerator to the callback.</summary>
    /// <remarks>A failed registration releases entries added by this call. Entries the desktop cannot release remain registered.</remarks>
    public Task RegisterGlobalShortcutsAsync(IEnumerable<string> accelerators, Action<string> pressed) =>
        RegisterGlobalShortcutsAsync(accelerators, pressed, null);

    /// <summary>Registers app-owned shortcuts and passes each accelerator to its press and release callbacks.</summary>
    public Task RegisterGlobalShortcutsAsync(IEnumerable<string> accelerators, Action<string> pressed, Action<string>? released)
    {
        ArgumentNullException.ThrowIfNull(pressed);
        var names = SnapshotShortcuts(accelerators);
        return DispatchAsync(() => RegisterShortcuts(names, pressed, null, released));
    }

    /// <summary>Releases a shortcut owned by the application, returning false if it was not registered.</summary>
    public Task<bool> UnregisterGlobalShortcutAsync(string accelerator) =>
        OnUiAsync(() => UnregisterShortcut(accelerator, null));

    /// <summary>Reports whether the app registered this accelerator through its managed shortcut API.</summary>
    /// <remarks>Each web document can query its own registrations through the desktop bridge.</remarks>
    public Task<bool> IsGlobalShortcutRegisteredAsync(string accelerator) =>
        OnUiAsync(() => IsShortcutRegistered(accelerator, null));

    /// <summary>Releases the specified app-owned shortcuts and returns the number released.</summary>
    public Task<int> UnregisterGlobalShortcutsAsync(IEnumerable<string> accelerators)
    {
        var names = SnapshotShortcuts(accelerators);
        return OnUiAsync(() => UnregisterShortcuts(names, null));
    }

    /// <summary>Releases all app-owned shortcuts and returns the number released.</summary>
    public Task<int> UnregisterAllGlobalShortcutsAsync() => OnUiAsync(() => UnregisterShortcuts(null, null));

    /// <summary>Returns the original accelerator strings of the app-owned shortcuts.</summary>
    public Task<string[]> GetRegisteredGlobalShortcutsAsync() => OnUiAsync(() => GetRegisteredShortcuts(null));

    private static string[] SnapshotShortcuts(IEnumerable<string> accelerators)
    {
        ArgumentNullException.ThrowIfNull(accelerators);
        var names = accelerators.Take(MaxShortcuts + 1).ToArray();
        if (names.Length > MaxShortcuts) throw new ArgumentException("Too many shortcuts in a batch.", nameof(accelerators));
        return names;
    }

    internal void RegisterShortcut(string accelerator, Action pressed, Document? owner, Action? released = null)
    {
        ArgumentNullException.ThrowIfNull(pressed);
        RegisterShortcuts([accelerator], _ => pressed(), owner, released is null ? null : _ => released());
    }

    internal void RegisterShortcuts(string[] accelerators, Action<string> pressed, Document? owner, Action<string>? released = null)
    {
        if (accelerators.Length > MaxShortcuts - shortcuts.Count) throw new InvalidOperationException("Too many active shortcuts.");
        if (accelerators.Length == 0) return;
        var keys = shortcuts.Values.Select(shortcut => shortcut.Key).ToHashSet();
        var planned = new List<Shortcut>(accelerators.Length);
        foreach (var name in accelerators)
        {
            var key = Accelerator.Parse(name);
            if (key.Modifiers == 0 && key.Key.Length == 1) throw new ArgumentException("Global letters and digits require a modifier.");
            if (!keys.Add(key)) throw new InvalidOperationException("Shortcut already registered.");
            planned.Add(new(name, key, () => pressed(name), released is null ? null : () => released(name), owner));
        }

        var installed = new List<int>(planned.Count);
        try
        {
            foreach (var shortcut in planned) installed.Add(InstallShortcut(shortcut));
        }
        catch
        {
            foreach (var index in installed) TryRemoveShortcut(index);
            throw;
        }
    }

    private int InstallShortcut(Shortcut shortcut)
    {
        do { nextShortcut = nextShortcut % 0xbfff + 1; } while (shortcuts.ContainsKey(nextShortcut));
        if (Native.sp_hotkey(nextShortcut, shortcut.Key.Modifiers, shortcut.Key.Key) == 0)
            throw new PlatformNotSupportedException("Global shortcut unavailable or already in use.");
        shortcuts.Add(nextShortcut, shortcut);
        return nextShortcut;
    }

    internal bool IsShortcutRegistered(string accelerator, Document? owner)
    {
        var key = Accelerator.Parse(accelerator);
        return shortcuts.Values.Any(s => s.Owner == owner && s.Key == key);
    }

    internal bool UnregisterShortcut(string accelerator, Document? owner)
    {
        var key = Accelerator.Parse(accelerator);
        foreach (var (index, shortcut) in shortcuts)
        {
            if (shortcut.Owner == owner && shortcut.Key == key) return TryRemoveShortcut(index);
        }
        return false;
    }

    internal int UnregisterShortcuts(string[]? accelerators, Document? owner)
    {
        var keys = accelerators?.Select(Accelerator.Parse).ToHashSet();
        int released = 0;
        foreach (var (index, shortcut) in shortcuts)
        {
            if (shortcut.Owner == owner && (keys is null || keys.Contains(shortcut.Key)) && TryRemoveShortcut(index))
                released++;
        }
        return released;
    }

    internal string[] GetRegisteredShortcuts(Document? owner) => shortcuts.Values
        .Where(shortcut => shortcut.Owner == owner).Select(shortcut => shortcut.Name).Order(StringComparer.Ordinal).ToArray();

    private bool TryRemoveShortcut(int index) => Native.sp_hotkey(index, 0, null) != 0 && shortcuts.Remove(index);

    internal void ReleaseShortcuts(Document owner)
    {
        foreach (var (index, shortcut) in shortcuts)
        {
            if (shortcut.Owner != owner) continue;
            Native.sp_hotkey(index, 0, null);
            shortcuts.Remove(index);
        }
    }
}
