namespace Sharpite;

// Pending means GTK installed the menu but no shell is displaying it yet.
internal enum TrayStatus { Unavailable, Active, Pending }

/// <summary>Identifies the input that activated a desktop tray icon when the platform reports it.</summary>
public enum TrayActivationSource
{
    /// <summary>The platform reported an activation without the originating input.</summary>
    Unknown,
    /// <summary>The user activated the icon with a pointer.</summary>
    Pointer,
    /// <summary>The user activated the icon with the keyboard.</summary>
    Keyboard
}

/// <summary>Configures the tray icon, close behavior, and menu.</summary>
public sealed class TrayOptions
{
    internal string Tip = AppDomain.CurrentDomain.FriendlyName;
    internal string IconPath = "";
    internal bool CloseToTray = true;
    internal bool MenuOnLeftClick;
    internal MenuBuilder Items = new MenuBuilder().Open().Quit();
    internal Action<SharpiteApp, TrayActivationSource>? Activated;
    /// <summary>Sets the tray tooltip.</summary>
    /// <param name="text">Tooltip text.</param>
    /// <returns>This configuration.</returns>
    public TrayOptions Tooltip(string text) { Tip = text; return this; }
    /// <summary>Sets the tray icon file. Relative paths resolve from the app base directory.</summary>
    /// <param name="path">Icon file path.</param>
    /// <returns>This configuration.</returns>
    public TrayOptions Icon(string path) { IconPath = Path.GetFullPath(path, AppContext.BaseDirectory); return this; }
    /// <summary>Controls whether closing the main window hides it while the tray is active.</summary>
    /// <param name="enabled">Whether to hide instead of destroy; defaults to <see langword="true"/>.</param>
    /// <returns>This configuration.</returns>
    public TrayOptions HideOnClose(bool enabled = true) { CloseToTray = enabled; return this; }
    /// <summary>Opens the tray menu on a left click on Windows.</summary>
    /// <param name="enabled">Whether a left click opens a configured menu.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Keyboard activation and clicks while the menu is empty use <see cref="OnActivated"/>.</remarks>
    public TrayOptions ShowMenuOnLeftClick(bool enabled = true) { MenuOnLeftClick = enabled; return this; }

    /// <summary>Runs a callback when the user activates the tray icon directly.</summary>
    /// <param name="callback">The action to run on the UI thread, receiving the app and reported input source.</param>
    /// <returns>This configuration.</returns>
    public TrayOptions OnActivated(Action<SharpiteApp, TrayActivationSource> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Activated = callback;
        return this;
    }

    /// <summary>Replace the entire menu. No default items are added to the result.</summary>
    /// <param name="configure">Builds the replacement menu; an empty menu removes both defaults.</param>
    /// <returns>This configuration.</returns>
    /// <example><code>builder.UseTray(tray =&gt; tray.Menu(menu =&gt; menu.Open().Quit()));</code></example>
    public TrayOptions Menu(Action<MenuBuilder> configure)
    {
        Items = new();
        configure(Items);
        return this;
    }
}

/// <summary>Builds an ordered window or tray menu.</summary>
public sealed partial class MenuBuilder
{
    /// <summary>Adds an item that shows the main window.</summary>
    /// <param name="label">Display label.</param>
    /// <returns>This menu.</returns>
    public MenuBuilder Open(string label = "Open") => Item(label, app => app.RestoreMainWindow());
    /// <summary>Adds an item that quits the app.</summary>
    /// <param name="label">Display label.</param>
    /// <returns>This menu.</returns>
    public MenuBuilder Quit(string label = "Quit") => Item(label, app => app.Quit());
    /// <summary>Adds a separator.</summary>
    /// <returns>This menu.</returns>
    public MenuBuilder Separator() { Add(new("-", null, Flags: 1)); return this; }
    /// <summary>Adds an item with a callback.</summary>
    /// <param name="label">Single-line display label.</param>
    /// <param name="click">Callback invoked when selected.</param>
    /// <returns>This menu.</returns>
    /// <exception cref="ArgumentException">The label is empty, reserved, or contains a line break.</exception>
    public MenuBuilder Item(string label, Action click) => Item(label, _ => click());
    /// <summary>Adds an item with a callback receiving the app.</summary>
    /// <param name="label">Single-line display label.</param>
    /// <param name="click">Callback invoked when selected.</param>
    /// <returns>This menu.</returns>
    /// <exception cref="ArgumentException">The label is empty, reserved, or contains a line break.</exception>
    public MenuBuilder Item(string label, Action<SharpiteApp> click)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(click);
        if (label == "-" || label.IndexOfAny(['\n', '\r', '\0']) >= 0)
            throw new ArgumentException("Expected a single-line menu label.", nameof(label));
        Add(new(label, click));
        return this;
    }
}
