namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    internal readonly Dictionary<string, Action> Shortcuts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registers a global shortcut on startup. Registration fails if unavailable or already taken.</summary>
    public SharpiteBuilder GlobalShortcut(string accelerator, Action pressed)
    {
        ArgumentNullException.ThrowIfNull(pressed);
        Accelerator.Parse(accelerator);
        Shortcuts.Add(accelerator, pressed);
        return this;
    }
}

public sealed partial class SharpiteApp
{
    private sealed record Shortcut(Accelerator Key, Action Invoke, Document? Owner);
    private readonly Dictionary<int, Shortcut> shortcuts = [];
    private int nextShortcut;

    /// <summary>Registers a system-wide shortcut for this app until released or the event loop stops.</summary>
    public Task RegisterGlobalShortcutAsync(string accelerator, Action pressed) =>
        DispatchAsync(() => RegisterShortcut(accelerator, pressed, null));

    /// <summary>Releases a shortcut owned by the application, returning false if it was not registered.</summary>
    public Task<bool> UnregisterGlobalShortcutAsync(string accelerator) =>
        OnUiAsync(() => UnregisterShortcut(accelerator, null));

    /// <summary>Reports whether the app registered this accelerator through its managed shortcut API.</summary>
    /// <remarks>Each web document can query its own registrations through the desktop bridge.</remarks>
    public Task<bool> IsGlobalShortcutRegisteredAsync(string accelerator) =>
        OnUiAsync(() => IsShortcutRegistered(accelerator, null));

    internal void RegisterShortcut(string accelerator, Action pressed, Document? owner)
    {
        ArgumentNullException.ThrowIfNull(pressed);
        var key = Accelerator.Parse(accelerator);
        if (key.Modifiers == 0 && key.Key.Length == 1) throw new ArgumentException("Global letters and digits require a modifier.");
        if (shortcuts.Values.Any(s => s.Key == key)) throw new InvalidOperationException("Shortcut already registered.");
        if (shortcuts.Count >= 128) throw new InvalidOperationException("Too many active shortcuts.");
        do { nextShortcut = nextShortcut % 0xbfff + 1; } while (shortcuts.ContainsKey(nextShortcut));
        if (Native.sp_hotkey(nextShortcut, key.Modifiers, key.Key) == 0)
            throw new PlatformNotSupportedException("Global shortcut unavailable or already in use.");
        shortcuts.Add(nextShortcut, new(key, pressed, owner));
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
            if (shortcut.Owner != owner || shortcut.Key != key) continue;
            if (Native.sp_hotkey(index, 0, null) == 0) return false;
            return shortcuts.Remove(index);
        }
        return false;
    }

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
