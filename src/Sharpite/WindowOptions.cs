namespace Sharpite;

/// <summary>Configures the initial content and native appearance of a window.</summary>
public sealed partial class WindowOptions
{
    internal WindowOptions(string name) => Name = name;
    internal string Name { get; }
    internal string Caption = AppDomain.CurrentDomain.FriendlyName;
    internal int Width = 1040, Height = 720;
    internal bool Transparent;
    internal bool Frameless;
    internal string Page = "/";
    internal Uri? Remote;
    internal string? ResourceSchemeName;
    internal bool IsUpdateWindow;
    internal AppUpdate? InitialUpdate;
    internal MenuBuilder? Items;
    internal readonly Dictionary<string, HashSet<string>> Grants = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Sets the native window title.</summary>
    /// <param name="title">Window title.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions Title(string title) { Caption = DesktopInput.Text(title); return this; }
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
        DesktopInput.Size(width, height);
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
        ResourceSchemeName = null;
        return this;
    }
    /// <summary>Loads a page served by a registered resource handler in a trusted app window.</summary>
    /// <param name="scheme">Name passed to <see cref="SharpiteBuilder.RegisterResourceScheme"/>.</param>
    /// <param name="page">Root-relative resource path and optional query or fragment.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions NavigateResource(string scheme, string page = "/")
    {
        ResourceScheme.ValidateName(scheme);
        ArgumentNullException.ThrowIfNull(page);
        if (!page.StartsWith('/') || page.StartsWith("//", StringComparison.Ordinal) ||
            page.Contains('\\') || page.Any(char.IsControl))
            throw new ArgumentException("Use a root-relative resource path.", nameof(page));
        ResourceSchemeName = scheme;
        Page = page;
        Remote = null;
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
