namespace Sharpite;

/// <summary>Capabilities available to generated desktop bindings in a local window.</summary>
/// <remarks>Combine flags to grant only what a page needs. Remote pages never receive these capabilities.</remarks>
[Flags]
public enum DesktopAccess
{
    /// <summary>No desktop bindings. This is the default.</summary>
    None = 0,
    /// <summary>Read and control the calling window and observe its state.</summary>
    Window = 1,
    /// <summary>Zoom, print and navigate the calling webview's history.</summary>
    WebView = 2,
    /// <summary>Show native dialogs and receive user-selected paths.</summary>
    Dialogs = 4,
    /// <summary>Read text from the system clipboard.</summary>
    ClipboardRead = 8,
    /// <summary>Replace or clear the system clipboard.</summary>
    ClipboardWrite = 16,
    /// <summary>Open HTTP and HTTPS links in the default browser.</summary>
    Browser = 32,
    /// <summary>Show notifications using the application's identity.</summary>
    Notifications = 64,
    /// <summary>Read the app name, version and process platform.</summary>
    AppInfo = 128,
    /// <summary>Read standard directory paths and use lexical path operations.</summary>
    Paths = 256,
    /// <summary>Enumerate connected displays and their work areas.</summary>
    Displays = 512,
    /// <summary>Read system appearance and observe changes.</summary>
    Theme = 1 << 10,
    /// <summary>Receive full paths dropped by the user.</summary>
    FileDrops = 1 << 11,
    /// <summary>Read initial and forwarded process arguments, deep links, and opened file paths.</summary>
    Activation = 1 << 12,
    /// <summary>Register and release document-owned global keyboard shortcuts.</summary>
    Shortcuts = 1 << 13,
    /// <summary>Show context menus and receive menu commands.</summary>
    Menus = 1 << 14,
    /// <summary>Control desktop progress, badge and attention indicators.</summary>
    Taskbar = 1 << 15,
    /// <summary>Read the profile name and clear its cookies or disk cache.</summary>
    WebViewData = 1 << 16,
    /// <summary>Open the webview inspector.</summary>
    DevTools = 1 << 17,
    /// <summary>Inspect or change the current user's sign-in shortcut on Windows.</summary>
    Startup = 1 << 18,
    /// <summary>Save and reset remembered window placement.</summary>
    WindowState = 1 << 19,
    /// <summary>Show or hide all app windows and request application shutdown.</summary>
    AppLifecycle = 1 << 20,
    /// <summary>List, focus and close named local windows and open display-only local pages.</summary>
    WindowManagement = 1 << 21,
    /// <summary>Observe registered Jump List and Dock actions and choose which ones are visible.</summary>
    AppActions = 1 << 22,
    /// <summary>Read and modify persistent app settings. Grant only to trusted local pages.</summary>
    Settings = 1 << 23,
    /// <summary>Read local operating system details, including the current culture.</summary>
    OsInfo = 1 << 24,
    /// <summary>Read the local machine's host name.</summary>
    HostName = 1 << 25,
    /// <summary>Request a fresh launch of the current app after shutdown.</summary>
    AppRestart = 1 << 26,
    /// <summary>Write frontend entries to the app's logging pipeline.</summary>
    LogWrite = 1 << 27,
    /// <summary>Receive live host log entries from the opt-in webview log destination.</summary>
    LogRead = 1 << 28,
    /// <summary>Check the application's configured, signed update feed from a local page.</summary>
    UpdaterCheck = 1 << 29,
    /// <summary>Download, discard and install updates checked by this local document.</summary>
    UpdaterInstall = 1 << 30,
    /// <summary>Request graceful shutdown with a process exit code.</summary>
    AppExit = 1 << 31
}

internal static class DesktopInput
{
    internal static string Text(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0')) throw new ArgumentException("Native text cannot contain a null character.", nameof(value));
        return value;
    }

    internal static string ClipboardText(string value)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(Text(value)) > 4 * 1024 * 1024)
            throw new ArgumentException("Clipboard text is limited to 4 MiB per format.", nameof(value));
        return value;
    }

    internal static string FileName(string value)
    {
        if (Text(value) is "." or ".." || value.AsSpan().ContainsAny("/\\:"))
            throw new ArgumentException("Supply a file name without a directory or drive.", nameof(value));
        return value;
    }

    internal static string WebUrl(string value)
    {
        if (!Uri.TryCreate(Text(value), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || value.Contains('\\') || value.Any(char.IsControl))
            throw new ArgumentException("Supply an absolute HTTP or HTTPS address without credentials.", nameof(value));
        return uri.AbsoluteUri;
    }

    internal static void Size(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
    }

    internal static void Bounds((int Width, int Height) min, (int Width, int Height) max)
    {
        if (max != default && (min.Width > max.Width || min.Height > max.Height))
            throw new ArgumentException("The minimum window size cannot exceed the maximum size.");
    }
}

public sealed partial class WindowOptions
{
    internal bool WindowDecorations;
    internal bool WindowInputChanges;
    internal bool WindowWorkspaceChanges;
    internal bool WindowTaskbarChanges;
    internal bool WindowEnabledChanges;
    internal bool WindowContentProtectionChanges;
    internal bool WindowCaptionButtonChanges;
    internal bool WindowBottomPlacementChanges;
    internal bool WindowSimpleFullscreen;
    internal bool WindowFullscreenPlacement;
    internal bool NotificationPermissionChecks;
    internal bool FullWebViewDataClearing;
    internal readonly Dictionary<string, string> TaskbarOverlayIcons = new(StringComparer.Ordinal);

    /// <summary>Allows a local page to clear all data in its webview profile, including data shared with other windows.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowFullWebViewDataClearing()
    {
        FullWebViewDataClearing = true;
        return this;
    }

    /// <summary>Allows a local page to select an app-registered Windows taskbar overlay icon.</summary>
    /// <param name="name">The name the page passes to the taskbar binding.</param>
    /// <param name="path">An ICO file path relative to the application base directory.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowTaskbarOverlayIcon(string name, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (name.Length > 64 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new ArgumentException("Use up to 64 ASCII letters, digits, periods, hyphens or underscores.", nameof(name));
        if (!Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use an ICO file for the taskbar overlay.", nameof(path));
        TaskbarOverlayIcons.Add(name, Path.GetFullPath(path, AppContext.BaseDirectory));
        return this;
    }

    /// <summary>Allows a local page to check Windows desktop notification permission for this app.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowNotificationPermissionChecks()
    {
        NotificationPermissionChecks = true;
        return this;
    }

    /// <summary>Allows a local page to enter or leave simple fullscreen in its own window.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowSimpleFullscreen()
    {
        WindowSimpleFullscreen = true;
        return this;
    }

    /// <summary>Allows a local page to request fullscreen on a chosen desktop display.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowFullscreenPlacement()
    {
        WindowFullscreenPlacement = true;
        return this;
    }

    /// <summary>Allows a local page to read and change its window's always-on-bottom policy.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowBottomPlacementChanges()
    {
        WindowBottomPlacementChanges = true;
        return this;
    }

    /// <summary>Allows a local page to read and change its native window button policy.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowCaptionButtonChanges()
    {
        WindowCaptionButtonChanges = true;
        return this;
    }

    /// <summary>Allows a local page to read and set capture protection for its own window.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowContentProtectionChanges()
    {
        WindowContentProtectionChanges = true;
        return this;
    }

    /// <summary>Allows a local page to read and change whether its window accepts user input.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowEnabledChanges()
    {
        WindowEnabledChanges = true;
        return this;
    }

    /// <summary>Allows a local page to change whether its window appears in the taskbar.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowTaskbarChanges()
    {
        WindowTaskbarChanges = true;
        return this;
    }

    /// <summary>Allows a local page to request that its window appear on all workspaces.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowWorkspaceChanges()
    {
        WindowWorkspaceChanges = true;
        return this;
    }

    /// <summary>Allows a local page to change focus eligibility and pointer pass-through for this window.</summary>
    /// <remarks>Keep a way to restore interaction outside the page, such as a tray action.</remarks>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowInputChanges()
    {
        WindowInputChanges = true;
        return this;
    }

    /// <summary>Allows the packaged local page to change the calling window's native decorations.</summary>
    public WindowOptions AllowWindowDecorations()
    {
        WindowDecorations = true;
        return this;
    }

    internal bool DisplayOnly { get; private set; }

    internal void ConfigureViewer(string page, string title, int width, int height, bool vite)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(page);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (title.Length > 256 || title.Any(char.IsControl))
            throw new ArgumentException("Supply a title of at most 256 characters without control characters.", nameof(title));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, 8192);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, 8192);
        if (page.Length > 2048 || !page.StartsWith('/') || page.Contains("//", StringComparison.Ordinal) ||
            page.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '-' or '_' or '.' or '#')))
            throw new ArgumentException("Supply a root-relative HTML path with an optional hash route.", nameof(page));

        var path = page.Split('#', 2)[0];
        if (path is not ("/" or "/index.html") && (vite || !FrontendFiles.IsAsset(path[1..]) ||
            path.StartsWith("/src/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/_framework/", StringComparison.OrdinalIgnoreCase) ||
            Asset.ContentType(path) != "text/html"))
            throw new ArgumentException("Supply a local HTML page. Vite accepts only / and /index.html.", nameof(page));

        Title(title).Size(width, height).Navigate(page);
        DisplayOnly = true;
    }

    internal DesktopAccess Access;
    internal bool ClipboardHtml;
    internal bool ClipboardSensitiveText;
    internal (int Width, int Height) Minimum, Maximum;
    internal WindowSizeConstraints? ContentSizeLimits;
    internal (int X, int Y)? Origin;
    internal bool Centered, Topmost, FixedSize, StartFullscreen;

    /// <summary>Grants the specified desktop capabilities to the local page in this window. Grants accumulate.</summary>
    /// <param name="access">The capabilities to enable.</param>
    /// <returns>This configuration.</returns>
    /// <example><code>builder.MainWindow(w =&gt; w.AllowDesktop(DesktopAccess.Window | DesktopAccess.Dialogs));</code></example>
    public WindowOptions AllowDesktop(DesktopAccess access)
    {
        Access |= access;
        return this;
    }

    /// <summary>Allows a local page to write HTML and a plain-text fallback to the system clipboard.</summary>
    public WindowOptions AllowClipboardHtml()
    {
        ClipboardHtml = true;
        return this;
    }

    /// <summary>Allows a local page to write text marked as sensitive to the system clipboard.</summary>
    public WindowOptions AllowSensitiveClipboardText()
    {
        ClipboardSensitiveText = true;
        return this;
    }

    /// <summary>Sets the minimum window width and height in logical pixels.</summary>
    public WindowOptions MinSize(int width, int height)
    {
        DesktopInput.Size(width, height);
        if (ContentSizeLimits is { } limits) return SizeConstraints(limits.WithPair(true, width, height));
        DesktopInput.Bounds((width, height), Maximum);
        Minimum = (width, height);
        return this;
    }

    /// <summary>Sets the maximum window width and height in logical pixels.</summary>
    public WindowOptions MaxSize(int width, int height)
    {
        DesktopInput.Size(width, height);
        if (ContentSizeLimits is { } limits) return SizeConstraints(limits.WithPair(false, width, height));
        DesktopInput.Bounds(Minimum, (width, height));
        Maximum = (width, height);
        return this;
    }

    /// <summary>Configures the initial content size limits. Each dimension can be omitted independently.</summary>
    /// <param name="constraints">The limits in logical pixels. An empty value removes all configured limits.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions SizeConstraints(WindowSizeConstraints constraints)
    {
        constraints.Validate();
        ContentSizeLimits = constraints;
        Minimum = Maximum = default;
        return this;
    }

    /// <summary>Requests a screen position, overriding an earlier call to <see cref="Center"/>.</summary>
    /// <remarks>Coordinates are desktop pixels on Windows and desktop points on other platforms. Wayland may ignore positioning.</remarks>
    public WindowOptions Position(int x, int y) { Origin = (x, y); Centered = false; return this; }

    /// <summary>Requests centering on the current display, overriding a previous position.</summary>
    public WindowOptions Center() { Centered = true; Origin = null; return this; }

    /// <summary>Requests that the window stay above ordinary windows.</summary>
    public WindowOptions AlwaysOnTop(bool enabled = true) { Topmost = enabled; return this; }

    /// <summary>Enables or disables interactive resizing. Windows are resizable by default.</summary>
    public WindowOptions Resizable(bool enabled) { FixedSize = !enabled; return this; }

    /// <summary>Requests fullscreen presentation when the window opens.</summary>
    public WindowOptions Fullscreen(bool enabled = true) { StartFullscreen = enabled; return this; }
}
