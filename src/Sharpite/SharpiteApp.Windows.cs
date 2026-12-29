using System.Diagnostics.CodeAnalysis;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    /// <summary>Gets the open main window.</summary>
    public Window MainWindow => GetWindow("main");
    /// <summary>Finds an open window by name.</summary>
    /// <param name="name">Window name.</param>
    /// <returns>The open window.</returns>
    /// <exception cref="InvalidOperationException">No open window has that name.</exception>
    public Window GetWindow(string name) => TryGetWindow(name, out var window) ? window
        : throw new InvalidOperationException($"No open window named '{name}'.");
    /// <summary>Looks up a window that may already have closed.</summary>
    /// <param name="name">Window name.</param>
    /// <param name="window">The open window, or <see langword="null"/> when it is absent.</param>
    /// <returns>Whether a window with that name is open.</returns>
    public bool TryGetWindow(string name, [NotNullWhen(true)] out Window? window)
    {
        window = windows.Values.FirstOrDefault(w => w.Name == name);
        return window is not null;
    }
    /// <summary>Occurs when a window finishes navigating to its current document.</summary>
    public event Action<Window>? WindowReady;
    /// <summary>Occurs on the UI thread when a desktop webview reports a changed document title.</summary>
    /// <remarks>The title comes from the page. The window caption is controlled separately by the app.</remarks>
    public event Action<Window, string>? DocumentTitleChanged;

    /// <summary>Opens a named window while the event loop is running.</summary>
    /// <param name="name">Unique name of the new window.</param>
    /// <param name="configure">Initial window configuration.</param>
    /// <returns>The new window.</returns>
    /// <exception cref="InvalidOperationException">The app is not running or the caller is not on the UI thread.</exception>
    /// <exception cref="ArgumentException">A window with the same name is already open.</exception>
    public Window OpenWindow(string name, Action<WindowOptions> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!IsUiThread || !running || quitting) throw new InvalidOperationException("Open windows on the running UI thread via Dispatch.");
        if (windows.Values.Any(w => w.Name == name)) throw new ArgumentException("Window already open.", nameof(name));
        var options = new WindowOptions(name);
        configure(options);
        return Create(options);
    }

    private Window Create(WindowOptions options)
    {
        if (macActivationProhibited)
            throw new InvalidOperationException("Switch to Regular or Accessory before opening a window with the Prohibited macOS activation policy.");
        return Create(options, static window => window.CreateShell(), Native.sp_menu, Native.sp_close);
    }

    internal Window Create(WindowOptions options, Func<Window, Action?> createShell, Func<int, string, int> attachMenu, Action<int> close)
    {
        if (LocalhostOrigin is not null && (options.Remote is not null || options.ResourceSchemeName is not null))
            throw new InvalidOperationException("Localhost windows require a packaged local page.");
        var owner = options.OwnerName is { } name ? GetWindow(name) : null;
        if (owner is { ReleasingChildren: true })
            throw new InvalidOperationException("The owner window is closing.");
        var window = new Window(this, ++nextWindow, options, builder.ComponentFactory, LocalhostOrigin ?? assets?.DevServer)
        {
            Owner = owner
        };
        // Creation can call back into the host synchronously.
        windows[window.Id] = window;
        var opened = false;
        try
        {
            var attachBrowser = createShell(window);
            opened = true;
            if (owner is not null && Native.sp_extra(window.Id, Feature.Owner, owner.Id, "") == 0)
                throw new InvalidOperationException("Could not establish native window ownership.");
            if (options.Items is { } menu && attachMenu(window.Id, menu.Labels) == 0)
                throw new InvalidOperationException("Could not attach the window menu.");
            window.ApplyOptions();
            attachBrowser?.Invoke();
            return window;
        }
        catch
        {
            if (windows.TryRemove(window.Id, out _))
            {
                window.StopObservingCooperativeNativeOwner();
                window.EndDocument();
                if (opened) close(window.Id);
            }
            throw;
        }
    }
}
