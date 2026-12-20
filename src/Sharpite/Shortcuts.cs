namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal readonly Dictionary<string, (Action Pressed, Action? Released)> Shortcuts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registers a global shortcut on startup.</summary>
    /// <remarks>On Wayland, a rejected or unavailable binding is reported through the app error handler.</remarks>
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
    private sealed record Shortcut(string Name, Accelerator Key, Action Pressed, Action? Released, Document? Owner)
    {
        internal bool PortalPressObserved { get; set; }
    }
    private readonly Dictionary<int, Shortcut> shortcuts = [];
    private int nextShortcut;

    /// <summary>Registers a system-wide shortcut for this app until released or the event loop stops.</summary>
    public Task RegisterGlobalShortcutAsync(string accelerator, Action pressed) =>
        RegisterGlobalShortcutAsync(accelerator, pressed, null);

    /// <summary>Registers a system-wide shortcut with callbacks for press and release.</summary>
    public Task RegisterGlobalShortcutAsync(string accelerator, Action pressed, Action? released) =>
        OnUiAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(pressed);
            return RegisterShortcutsOnUi([accelerator], _ => pressed(), null, released is null ? null : _ => released());
        }).Unwrap();

    /// <summary>Registers a group of app-owned shortcuts and passes each triggered accelerator to the callback.</summary>
    /// <remarks>A failed registration releases entries added by this call. Entries the desktop cannot release remain registered.</remarks>
    public Task RegisterGlobalShortcutsAsync(IEnumerable<string> accelerators, Action<string> pressed) =>
        RegisterGlobalShortcutsAsync(accelerators, pressed, null);

    /// <summary>Registers app-owned shortcuts and passes each accelerator to its press and release callbacks.</summary>
    public Task RegisterGlobalShortcutsAsync(IEnumerable<string> accelerators, Action<string> pressed, Action<string>? released)
    {
        ArgumentNullException.ThrowIfNull(pressed);
        var names = SnapshotShortcuts(accelerators);
        return OnUiAsync(() => RegisterShortcutsOnUi(names, pressed, null, released)).Unwrap();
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

    internal void RegisterShortcuts(string[] accelerators, Action<string> pressed, Document? owner, Action<string>? released = null) =>
        InstallShortcuts(PrepareShortcuts(accelerators, pressed, owner, released));

    internal Task RegisterShortcutsOnUi(string[] accelerators, Action<string> pressed, Document? owner,
        Action<string>? released, CancellationToken token = default)
    {
        var planned = PrepareShortcuts(accelerators, pressed, owner, released);
        if (usesHotkeyPortal && planned.Length > 0) return RegisterPortalShortcutsAsync(planned, owner, token);
        InstallShortcuts(planned);
        return Task.CompletedTask;
    }

    private static Shortcut[] PrepareShortcuts(string[] accelerators, Action<string> pressed, Document? owner, Action<string>? released)
    {
        if (accelerators.Length > MaxShortcuts) throw new InvalidOperationException("Too many active shortcuts.");
        return accelerators.Select(name => CreateShortcut(name, () => pressed(name), released is null ? null : () => released(name), owner)).ToArray();
    }

    private static Shortcut CreateShortcut(string name, Action pressed, Action? released, Document? owner)
    {
        var key = Accelerator.Parse(name);
        if (key.Modifiers == 0 && key.Key.Length == 1) throw new ArgumentException("Global letters and digits require a modifier.");
        return new(name, key, pressed, released, owner);
    }

    private void ValidateShortcuts(Shortcut[] planned)
    {
        if (planned.Length > MaxShortcuts - shortcuts.Count) throw new InvalidOperationException("Too many active shortcuts.");
        var keys = shortcuts.Values.Select(shortcut => shortcut.Key).ToHashSet();
        foreach (var shortcut in planned)
            if (!keys.Add(shortcut.Key)) throw new InvalidOperationException("Shortcut already registered.");
    }

    private void InstallShortcuts(Shortcut[] planned)
    {
        ValidateShortcuts(planned);
        var installed = new List<int>(planned.Length);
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
        var index = NextShortcutIndex();
        if (Native.sp_hotkey(index, shortcut.Key.Modifiers, shortcut.Key.Key) != 1)
            throw new PlatformNotSupportedException("Global shortcut unavailable or already in use.");
        shortcuts.Add(index, shortcut);
        return index;
    }

    private int NextShortcutIndex()
    {
        do { nextShortcut = nextShortcut % 0xbfff + 1; }
        while (shortcuts.ContainsKey(nextShortcut) || portalShortcutBatch?.Entries.ContainsKey(nextShortcut) == true);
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
        if (portalShortcutBatch is { } batch && batch.Owner == owner) CancelPortalShortcuts(batch);
        foreach (var (index, shortcut) in shortcuts)
        {
            if (shortcut.Owner != owner) continue;
            Native.sp_hotkey(index, 0, null);
            shortcuts.Remove(index);
        }
    }

    private void ClearShortcuts()
    {
        if (portalShortcutBatch is { } batch) CancelPortalShortcuts(batch);
        foreach (var index in shortcuts.Keys) Native.sp_hotkey(index, 0, null);
        shortcuts.Clear();
    }
}
