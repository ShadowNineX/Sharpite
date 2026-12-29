using System.Globalization;
using System.Text.Json;

namespace Sharpite;

internal readonly record struct Accelerator(int Modifiers, string Key)
{
    internal static Accelerator Parse(string accelerator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accelerator);
        var parts = accelerator.ToUpperInvariant().Split('+', StringSplitOptions.TrimEntries);
        int modifiers = 0;
        foreach (var part in parts[..^1])
        {
            var flag = part switch
            {
                "ALT" => 1,
                "CTRL" or "CONTROL" => 2,
                "SHIFT" => 4,
                "SUPER" or "WIN" or "CMD" => 8,
                _ => 0
            };
            if (flag == 0 || (modifiers & flag) != 0)
                throw new ArgumentException("Expected distinct Ctrl, Shift, Alt or Super modifiers.", nameof(accelerator));
            modifiers |= flag;
        }
        var key = parts[^1];
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) return new(modifiers, key);
        if (key.Length is 2 or 3 && key[0] == 'F' && key[1] != '0' &&
            int.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 24)
            return new(modifiers, key);
        throw new ArgumentException("Expected a letter, digit or F1 through F24.", nameof(accelerator));
    }
}

/// <summary>Standard commands handled by the desktop application or window.</summary>
public enum ApplicationMenuRole
{
    /// <summary>Displays the native About dialog on Windows, macOS or supported Linux adapters.</summary>
    About = 1,

    /// <summary>Hides this application on macOS, or the invoking window on Windows.</summary>
    Hide = 2,

    /// <summary>Hides other applications.</summary>
    HideOthers = 3,

    /// <summary>Shows hidden applications.</summary>
    ShowAll = 4,
}

public sealed partial class MenuBuilder
{
    private const int NativeSectionHeader = 32;
    private const int NativeApplicationRoleShift = 6;
    private const int NativeConfiguredAbout = 5 << NativeApplicationRoleShift;
    private sealed record Entry(string Label, Action<SharpiteApp>? Click, int Flags = 0, int Depth = 0,
        Accelerator? Shortcut = null, Action<bool>? Toggle = null, string? Id = null, bool IsSectionHeader = false,
        ApplicationMenuRole? Role = null, AboutMetadata? About = null);
    private readonly List<Entry> entries = [];

    internal string Labels => SerializeLabels(OperatingSystem.IsMacOSVersionAtLeast(14), OperatingSystem.IsMacOS(),
        Native.Windows, entries.Exists(item => item.Role == ApplicationMenuRole.About) && Native.GtkAboutAvailable);

    internal string SerializeLabels(bool nativeSectionHeaders, bool nativeApplicationRoles = false,
        bool windowsApplicationRoles = false, bool gtkAboutAvailable = false) =>
        entries.All(e => e.Depth == 0 && e.Flags <= 1 && e.Shortcut is null)
        ? string.Join('\n', entries.Select(e => e.Label))
        : string.Join('\n', entries.Select(e =>
        {
            var flags = e.Flags;
            if (e.IsSectionHeader && nativeSectionHeaders) flags |= NativeSectionHeader;
            if (e.Role is { } role)
            {
                if (nativeApplicationRoles) flags |= e.About is null ? (int)role << NativeApplicationRoleShift : NativeConfiguredAbout;
                else if ((windowsApplicationRoles && HasWindowsApplicationRole(role)) ||
                    (gtkAboutAvailable && role == ApplicationMenuRole.About)) flags &= ~16;
            }
            return FormattableString.Invariant($"{e.Depth}\t{flags}\t{e.Shortcut?.Modifiers ?? 0}\t{e.Shortcut?.Key}\t{e.Label}");
        }));

    private void Add(Entry entry)
    {
        if (entries.Count >= 512 || entry.Depth > 12 || entry.Label.Length > 512 ||
            string.IsNullOrWhiteSpace(entry.Label) || entry.Label.Any(char.IsControl) ||
            (entry.Label == "-" && entry.Flags != 1))
            throw new ArgumentException("Invalid menu label, depth or item count.");
        if (entry.Id is not null && entries.Any(e => e.Id == entry.Id))
            throw new ArgumentException("Duplicate menu item ID.");
        entries.Add(entry);
    }

    /// <summary>Assigns a stable ID to the most recently added item.</summary>
    /// <param name="id">A nonempty, single-line identifier unique within the menu.</param>
    /// <returns>This menu.</returns>
    public MenuBuilder Id(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Length > 128 || id.Any(char.IsControl)) throw new ArgumentException("Invalid menu item ID.", nameof(id));
        if (entries.Count == 0 || entries[^1].Flags == 1) throw new InvalidOperationException("Add an item before assigning an ID.");
        if (entries.Take(entries.Count - 1).Any(e => e.Id == id)) throw new ArgumentException("Duplicate menu item ID.", nameof(id));
        entries[^1] = entries[^1] with { Id = id };
        return this;
    }

    internal MenuBuilder Updated(string id, string? label, bool? enabled, bool? isChecked)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var index = entries.FindIndex(e => e.Id == id);
        if (index < 0) throw new KeyNotFoundException($"No menu item named '{id}'.");
        var item = entries[index];
        if (item.IsSectionHeader && enabled == true)
            throw new InvalidOperationException("Menu section headings cannot be enabled.");
        if (item.Role.HasValue && enabled.HasValue)
            throw new InvalidOperationException("The native application owns this menu role's availability.");
        if (isChecked.HasValue && item.Toggle is null) throw new InvalidOperationException("The menu item is not a checkbox.");
        var flags = item.Flags;
        if (enabled.HasValue) flags = enabled.Value ? flags & ~16 : flags | 16;
        if (isChecked.HasValue) flags = isChecked.Value ? flags | 8 : flags & ~8;
        var copy = new MenuBuilder();
        for (var i = 0; i < entries.Count; i++)
            copy.Add(i == index ? item with { Label = label ?? item.Label, Flags = flags } : entries[i]);
        return copy;
    }

    /// <summary>Adds a window menu command with a keyboard accelerator such as Ctrl+Shift+S.</summary>
    public MenuBuilder Item(string label, string accelerator, Action click)
    {
        ArgumentNullException.ThrowIfNull(click);
        var shortcut = Accelerator.Parse(accelerator);
        if (OperatingSystem.IsWindows() && (shortcut.Modifiers & 8) != 0)
            throw new PlatformNotSupportedException("Windows menu accelerators do not support the Windows key.");
        Add(new(label, _ => click(), Shortcut: shortcut));
        return this;
    }

    /// <summary>Adds a non-interactive menu item.</summary>
    public MenuBuilder Disabled(string label) { Add(new(label, null, Flags: 16)); return this; }

    /// <summary>Adds a non-interactive heading for a group of menu items.</summary>
    /// <param name="label">The heading to display.</param>
    /// <returns>This menu.</returns>
    /// <remarks>macOS 14 and later use a native section heading. Other desktop versions use a disabled item.</remarks>
    public MenuBuilder SectionHeader(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        Add(new(label, null, Flags: 16, IsSectionHeader: true));
        return this;
    }

    /// <summary>Adds a standard application command.</summary>
    /// <param name="role">The native command to invoke.</param>
    /// <param name="label">Optional display text. A null value selects the standard label.</param>
    /// <returns>This menu.</returns>
    /// <remarks>Windows supports About and Hide. From a Windows tray menu, Hide targets the open main window.
    /// GTK 3 supports About. Unsupported adapter roles display disabled entries.</remarks>
    public MenuBuilder ApplicationRole(ApplicationMenuRole role, string? label = null)
    {
        var standardLabel = role switch
        {
            ApplicationMenuRole.About => "About",
            ApplicationMenuRole.Hide => "Hide",
            ApplicationMenuRole.HideOthers => "Hide Others",
            ApplicationMenuRole.ShowAll => "Show All",
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };
        Add(new(label ?? standardLabel, null, Flags: 16, Role: role));
        return this;
    }

    /// <summary>Adds an About command with presentation details specific to this menu item.</summary>
    /// <param name="metadata">The trusted desktop About details.</param>
    /// <param name="label">Optional menu label. A null value selects About.</param>
    /// <returns>This menu.</returns>
    /// <remarks>Windows, macOS and GTK 3 display a native dialog. Unsupported adapters display a disabled entry.</remarks>
    public MenuBuilder About(AboutMetadata metadata, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        Add(new(label ?? "About", null, Flags: 16, Role: ApplicationMenuRole.About, About: metadata.Snapshot()));
        return this;
    }

    /// <summary>Adds a checkable item and reports its new value when toggled.</summary>
    public MenuBuilder Checkbox(string label, bool isChecked, Action<bool> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        Add(new(label, null, Flags: isChecked ? 12 : 4, Toggle: changed));
        return this;
    }

    /// <summary>Adds a nested group of commands.</summary>
    public MenuBuilder Submenu(string label, Action<MenuBuilder> configure)
    {
        var child = new MenuBuilder();
        configure(child);
        if (child.entries.Count == 0) throw new ArgumentException("A submenu needs at least one entry.", nameof(configure));
        if (child.entries.Any(item => item.Id is not null && entries.Any(existing => existing.Id == item.Id)))
            throw new ArgumentException("Duplicate menu item ID.", nameof(configure));
        Add(new(label, null, Flags: 2));
        foreach (var item in child.entries) Add(item with { Depth = item.Depth + 1 });
        return this;
    }

    private static bool HasWindowsApplicationRole(ApplicationMenuRole role) =>
        role is ApplicationMenuRole.About or ApplicationMenuRole.Hide;

    internal void Click(int index, SharpiteApp app, Action? refresh = null,
        Action<ApplicationMenuRole>? windowsRole = null, Action<AboutMetadata>? configuredAbout = null)
    {
        if ((uint)index >= entries.Count) return;
        var item = entries[index];
        if (item.About is { } metadata)
        {
            if (Native.Windows || OperatingSystem.IsMacOS() || Native.GtkAboutAvailable) configuredAbout?.Invoke(metadata);
            return;
        }
        if (item.Role is { } role && ((Native.Windows && HasWindowsApplicationRole(role)) ||
            (role == ApplicationMenuRole.About && Native.GtkAboutAvailable)))
        {
            windowsRole?.Invoke(role);
            return;
        }
        if ((item.Flags & 16) != 0) return;
        if (item.Toggle is { } toggle)
        {
            entries[index] = item with { Flags = item.Flags ^ 8 };
            refresh?.Invoke();
            toggle((item.Flags & 8) == 0);
        }
        else item.Click?.Invoke(app);
    }

    internal static MenuBuilder FromJson(JsonElement items, Action<string> select)
    {
        var menu = new MenuBuilder();
        var count = 0;
        void Populate(MenuBuilder target, JsonElement rows, int level)
        {
            if (level > 12) throw new ArgumentException("Menu nesting limit exceeded.");
            foreach (var row in rows.EnumerateArray())
            {
                if (++count > 512) throw new ArgumentException("Menu item limit exceeded.");
                if (row.TryGetProperty("sectionHeader", out var sectionHeader) && sectionHeader.GetBoolean())
                {
                    if (row.TryGetProperty("id", out _) || row.TryGetProperty("children", out _) ||
                        row.TryGetProperty("checked", out _) || row.TryGetProperty("accelerator", out _) ||
                        row.TryGetProperty("separator", out _) || row.TryGetProperty("disabled", out _))
                        throw new ArgumentException("Section headings cannot have command properties.");
                    target.SectionHeader(row.GetProperty("label").GetString() ?? throw new ArgumentException("Missing label."));
                    continue;
                }
                if (row.TryGetProperty("separator", out var separator) && separator.GetBoolean()) { target.Separator(); continue; }
                var label = row.GetProperty("label").GetString() ?? throw new ArgumentException("Missing label.");
                if (row.TryGetProperty("children", out var children))
                    target.Submenu(label, child => Populate(child, children, level + 1));
                else if (row.TryGetProperty("disabled", out var disabled) && disabled.GetBoolean()) target.Disabled(label);
                else
                {
                    var id = DesktopInput.Text(row.GetProperty("id").GetString() ?? throw new ArgumentException("Missing id."));
                    if (row.TryGetProperty("checked", out var check)) target.Checkbox(label, check.GetBoolean(), _ => select(id));
                    else target.Item(label, () => select(id));
                }
            }
        }
        Populate(menu, items, 0);
        return menu;
    }
}

public sealed partial class Window
{
    private MenuBuilder? contextMenu;
    private bool showingContextMenu;

    /// <summary>Shows a native context menu at the pointer. Selection invokes the configured command.</summary>
    public Task ShowContextMenuAsync(Action<MenuBuilder> configure)
    {
        var menu = new MenuBuilder();
        configure(menu);
        return app.DispatchAsync(() => ShowContextMenu(menu));
    }

    private void ShowContextMenu(MenuBuilder menu)
    {
        if (menu.Labels.Length == 0) throw new ArgumentException("Empty context menu.", nameof(menu));
        if (showingContextMenu) throw new InvalidOperationException("A menu is already open.");
        showingContextMenu = true;
        try
        {
            contextMenu = menu;
            if (OperatingSystem.IsWindowsVersionAtLeast(10))
            {
                var index = WindowsMenu.Context(Id, menu.Labels);
                if (index >= 0) { ContextSelected(index); return; }
                contextMenu = null;
                if (index == -1) return;
            }
            else if (!OperatingSystem.IsWindows() && Native.sp_context_menu(Id, menu.Labels) != 0) return;
            contextMenu = null;
            throw new PlatformNotSupportedException("Context menus are unavailable.");
        }
        finally { showingContextMenu = false; }
    }

    internal void ContextSelected(int index)
    {
        var selected = contextMenu;
        contextMenu = null;
        if (selected is not null)
            app.Post(() => selected.Click(index, app, windowsRole: role => app.InvokeApplicationRole(Id, role),
                configuredAbout: metadata => app.InvokeConfiguredAbout(Id, metadata)));
    }
}
