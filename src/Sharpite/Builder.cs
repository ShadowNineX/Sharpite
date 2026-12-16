using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Sharpite;

/// <summary>Configures services, windows, and desktop features before building an app.</summary>
public sealed class SharpiteBuilder
{
    internal readonly HashSet<Type> Exports = [];
    internal readonly Dictionary<string, WindowOptions> Definitions = new(StringComparer.Ordinal)
    {
        ["main"] = new("main")
    };
    internal TrayOptions? Tray;
    internal Func<Window, IComponentHost>? ComponentFactory;
    /// <summary>Gets the app service registrations. Registration alone does not expose a service to JavaScript.</summary>
    public IServiceCollection Services { get; } = new ServiceCollection();
    /// <summary>Exposes the generated public contract of a registered service to permitted documents.</summary>
    /// <typeparam name="T">The registered service contract type.</typeparam>
    /// <returns>This builder.</returns>
    /// <example><code>builder.Services.AddSingleton&lt;ISettings, Settings&gt;();
    /// builder.Expose&lt;ISettings&gt;();</code></example>
    public SharpiteBuilder Expose<T>() { Exports.Add(typeof(T)); return this; }
    /// <summary>Registers a service and exposes the public methods of its contract to permitted documents.</summary>
    /// <typeparam name="TService">The contract that defines the generated JavaScript client.</typeparam>
    /// <typeparam name="TImplementation">The concrete type created by dependency injection.</typeparam>
    /// <param name="lifetime">Defaults to one service instance per connected document.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Use <see cref="Expose{T}"/> for an existing registration or a custom factory.</remarks>
    /// <example><code>builder.Expose&lt;ISettings, Settings&gt;();</code></example>
    public SharpiteBuilder Expose<TService, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(
        ServiceLifetime lifetime = ServiceLifetime.Scoped)
        where TService : class
        where TImplementation : class, TService
    {
        Services.Add(ServiceDescriptor.Describe(typeof(TService), typeof(TImplementation), lifetime));
        return Expose<TService>();
    }

    /// <summary>Configures the main window, which exists by default.</summary>
    /// <param name="configure">Configuration applied to the main window.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder MainWindow(Action<WindowOptions> configure) => Window("main", configure);
    /// <summary>Creates or updates a named window definition.</summary>
    /// <param name="name">Unique window name.</param>
    /// <param name="configure">Configuration applied to the window.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public SharpiteBuilder Window(string name, Action<WindowOptions> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Definitions.TryGetValue(name, out var window))
            Definitions.Add(name, window = new(name));
        configure(window);
        return this;
    }
    /// <summary>Enables the system tray. By default its menu contains Open and Quit, and closing the main window hides it.</summary>
    /// <param name="configure">Optional tray configuration.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder UseTray(Action<TrayOptions>? configure = null)
    {
        Tray = new();
        configure?.Invoke(Tray);
        return this;
    }
    /// <summary>Builds the app and its root service provider.</summary>
    /// <returns>The app. Dispose it after its event loop ends.</returns>
    public SharpiteApp Build() => new(this);
}

/// <summary>Configures the initial content and native appearance of a window.</summary>
public sealed class WindowOptions
{
    internal WindowOptions(string name) => Name = name;
    internal string Name { get; }
    internal string Caption = AppDomain.CurrentDomain.FriendlyName;
    internal int Width = 1040, Height = 720;
    internal bool Transparent;
    internal bool Frameless;
    internal string Page = "/";
    internal Uri? Remote;
    internal MenuBuilder? Items;
    internal readonly Dictionary<string, HashSet<string>> Grants = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Sets the native window title.</summary>
    /// <param name="title">Window title.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions Title(string title) { Caption = title; return this; }
    /// <summary>Allows the desktop to show through transparent areas of the web page.</summary>
    /// <param name="enabled">Enable transparency for this window. Windows are opaque by default.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Use CSS background colors with an alpha channel to tint the page while keeping text and controls opaque.
    /// The system webview and desktop compositor must support transparency.</remarks>
    /// <example><code>builder.MainWindow(window =&gt; window.TransparentBackground());</code></example>
    public WindowOptions TransparentBackground(bool enabled = true) { Transparent = enabled; return this; }
    /// <summary>Removes the native window frame so the page can supply its own title bar and controls.</summary>
    /// <param name="enabled">Remove the frame. The native frame is shown by default.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>On local pages, set the CSS property <c>--sharpite-region</c> to <c>drag</c>, <c>no-drag</c>,
    /// <c>minimize</c>, <c>maximize</c>, <c>restore</c>, <c>toggle-maximize</c> or <c>close</c>.
    /// Windows 11 can show Snap Layouts over a visible maximize or toggle-maximize button.
    /// Provide a way to close or quit the app.</remarks>
    /// <example><code>builder.MainWindow(window =&gt; window.Borderless().TransparentBackground());</code></example>
    public WindowOptions Borderless(bool enabled = true) { Frameless = enabled; return this; }
    /// <summary>Sets the initial window dimensions.</summary>
    /// <param name="width">Width in logical pixels, greater than zero.</param>
    /// <param name="height">Height in logical pixels, greater than zero.</param>
    /// <returns>This configuration.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive.</exception>
    public WindowOptions Size(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
        return this;
    }
    /// <summary>Selects a root-relative app page or an absolute HTTPS remote page.</summary>
    /// <param name="page">Local path or remote HTTPS URL.</param>
    /// <returns>This configuration.</returns>
    /// <exception cref="ArgumentException">The remote URL is invalid or uses the reserved app host.</exception>
    public WindowOptions Navigate(string page)
    {
        if (page.StartsWith('/') && !page.StartsWith("//") && !page.Contains('\\'))
        {
            Page = page;
            Remote = null;
        }
        else Remote = WebOrigin.Parse(page);
        return this;
    }
    /// <summary>Grant exact method, event or request names for this remote window.</summary>
    /// <param name="origin">Exact HTTPS origin, without a path, query, or fragment.</param>
    /// <param name="members">Exact generated method, event, or request names to allow.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Remote pages are denied access unless explicitly granted. Platform support may restrict remote bridge access.</remarks>
    /// <exception cref="ArgumentException">The origin is invalid or contains a path, query, or fragment.</exception>
    public WindowOptions AllowOrigin(string origin, params string[] members)
    {
        var uri = WebOrigin.Parse(origin);
        if (uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            throw new ArgumentException("Supply an origin without a path, query or fragment.", nameof(origin));
        Grants[WebOrigin.Key(uri)] = new(members, StringComparer.Ordinal);
        return this;
    }
    /// <summary>Replaces the window menu with the supplied items.</summary>
    /// <param name="configure">Builds the menu.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions Menu(Action<MenuBuilder> configure)
    {
        Items = new();
        configure(Items);
        return this;
    }
}

internal static class WebOrigin
{
    internal static Uri Parse(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length != 0 || uri.Host.Length == 0 || uri.Host == "sharpite.localhost")
            throw new ArgumentException("Use an HTTPS site or a root-relative app path.", nameof(value));
        return uri;
    }
    internal static string Key(Uri uri) =>
        new UriBuilder(uri.Scheme, uri.IdnHost, uri.Port).Uri.GetLeftPart(UriPartial.Authority);
    internal static bool Matches(Uri a, Uri b) => StringComparer.OrdinalIgnoreCase.Equals(Key(a), Key(b));
}

/// <summary>Configures the tray icon, close behavior, and menu.</summary>
public sealed class TrayOptions
{
    internal string Tip = AppDomain.CurrentDomain.FriendlyName;
    internal string IconPath = "";
    internal bool CloseToTray = true;
    internal MenuBuilder Items = new MenuBuilder().Open().Quit();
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
public sealed class MenuBuilder
{
    private readonly List<(string Label, Action<SharpiteApp>? Click)> entries = [];
    internal string Labels => string.Join('\n', entries.Select(item => item.Label));
    /// <summary>Adds an item that shows the main window.</summary>
    /// <param name="label">Display label.</param>
    /// <returns>This menu.</returns>
    public MenuBuilder Open(string label = "Open") => Item(label, app => app.MainWindow.Show());
    /// <summary>Adds an item that quits the app.</summary>
    /// <param name="label">Display label.</param>
    /// <returns>This menu.</returns>
    public MenuBuilder Quit(string label = "Quit") => Item(label, app => app.Quit());
    /// <summary>Adds a separator.</summary>
    /// <returns>This menu.</returns>
    public MenuBuilder Separator() { entries.Add(("-", null)); return this; }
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
        entries.Add((label, click));
        return this;
    }
    internal void Click(int index, SharpiteApp app)
    {
        if ((uint)index < entries.Count) entries[index].Click?.Invoke(app);
    }
}
