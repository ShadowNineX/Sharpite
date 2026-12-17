namespace Sharpite;

public sealed partial class SharpiteApp
{
    /// <summary>Shows all open application windows in creation order.</summary>
    public void Show() => Dispatch(() =>
    {
        foreach (var window in Windows) window.Show();
    });

    /// <summary>Hides all open application windows without closing their documents.</summary>
    /// <remarks>Provide a way to show the windows again, such as a tray command.</remarks>
    public void Hide() => Dispatch(() =>
    {
        foreach (var window in Windows) window.Hide();
    });

    /// <summary>Lists the names of open local windows in creation order, including hidden windows.</summary>
    public string[] ListWindowNames() =>
        Windows.Where(window => window.Options.Remote is null).Select(window => window.Name).ToArray();

    /// <summary>Opens a display-only local HTML window on the running UI thread.</summary>
    /// <param name="name">Unique name of up to 64 ASCII letters, digits, underscores or hyphens, beginning with a letter or digit.</param>
    /// <param name="page">Root-relative HTML path. A Vite session accepts only / and /index.html. A hash route is optional.</param>
    /// <param name="title">Nonblank window title of at most 256 characters without control characters.</param>
    /// <param name="width">Width in logical pixels, from 1 through 8192.</param>
    /// <param name="height">Height in logical pixels, from 1 through 8192.</param>
    /// <returns>The new window. Its page has no host bridge, desktop capabilities or Razor renderer.</returns>
    /// <remarks>Names configured on the builder, including main, are reserved. Use <see cref="OpenWindow"/> for a trusted window.</remarks>
    public Window OpenLocalWindow(string name, string page, string title, int width, int height)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 64 || !char.IsAsciiLetterOrDigit(name[0]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new ArgumentException("Supply a short alphanumeric window name with optional hyphens and underscores.", nameof(name));
        if (builder.Definitions.Keys.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Window name reserved by the app.", nameof(name));

        return OpenWindow(name, options => options.ConfigureViewer(page, title, width, height, Assets.DevServer is not null));
    }

    /// <summary>Opens a display-only local HTML window from any thread.</summary>
    /// <inheritdoc cref="OpenLocalWindow"/>
    public Task<Window> OpenLocalWindowAsync(string name, string page, string title, int width, int height) =>
        OnUiAsync(() => OpenLocalWindow(name, page, title, width, height));

    /// <summary>Shows and focuses an open local window with the specified name.</summary>
    /// <returns>Whether a matching local window was found.</returns>
    public bool FocusWindow(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!TryGetWindow(name, out var window) || window.Options.Remote is not null) return false;
        window.Show();
        return true;
    }

    /// <summary>Requests closure of an open local window with the specified name.</summary>
    /// <returns>Whether a matching local window was found. Normal close handlers and tray behavior still apply.</returns>
    public bool CloseWindow(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!TryGetWindow(name, out var window) || window.Options.Remote is not null) return false;
        window.Close();
        return true;
    }
}
