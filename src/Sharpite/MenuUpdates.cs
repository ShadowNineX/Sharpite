namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Replaces this window's native menu.</summary>
    /// <param name="configure">Builds the new menu.</param>
    /// <returns>A task completed after the menu is installed.</returns>
    public Task SetMenuAsync(Action<MenuBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var menu = new MenuBuilder();
        configure(menu);
        return app.DispatchAsync(() => InstallMenu(menu));
    }

    /// <summary>Reads whether the window menu bar is visible on Windows or GTK.</summary>
    /// <returns>False when the window has no visible menu, or null when the operation is unavailable.</returns>
    public Task<bool?> GetMenuVisibleAsync() => app.OnUiAsync<bool?>(() =>
        Native.Windows ? WindowsHost.Find(Id)?.IsMenuVisible :
        OperatingSystem.IsLinux() ? Native.GetGtkMenuVisible(Id) : null);

    /// <summary>Shows or hides the existing window menu bar on Windows or GTK.</summary>
    /// <param name="visible">Whether to show the menu bar.</param>
    /// <returns>True when the configured menu is in the requested state, or false when no menu is configured or the operation is unavailable.</returns>
    /// <remarks>Menu items and their keyboard shortcuts remain configured when the bar is hidden.</remarks>
    public Task<bool> SetMenuVisibleAsync(bool visible) => app.OnUiAsync(() =>
        Native.Windows ? WindowsHost.Find(Id)?.SetMenuVisible(visible) == true :
        OperatingSystem.IsLinux() && Native.SetGtkMenuVisible(Id, visible));

    /// <summary>Updates an identified item while retaining its callback.</summary>
    /// <param name="id">The item's stable ID.</param>
    /// <param name="label">New label, or null to leave it unchanged.</param>
    /// <param name="enabled">New enabled state, or null to leave it unchanged.</param>
    /// <param name="isChecked">New checkbox state, or null to leave it unchanged.</param>
    /// <returns>A task completed after the menu is installed.</returns>
    public Task UpdateMenuItemAsync(string id, string? label = null, bool? enabled = null, bool? isChecked = null) =>
        app.DispatchAsync(() => InstallMenu((Options.Items ?? throw new InvalidOperationException("No window menu is configured."))
            .Updated(id, label, enabled, isChecked)));

    private void InstallMenu(MenuBuilder menu)
    {
        if (Native.sp_menu(Id, menu.Labels) == 0) throw new InvalidOperationException("Could not attach the window menu.");
        Options.Items = menu;
    }
}

public sealed partial class SharpiteApp
{
    /// <summary>Changes the configured tray icon's tooltip.</summary>
    /// <param name="tooltip">The new text. A null value clears the tooltip.</param>
    /// <returns>A task completed after the native tray accepts the tooltip.</returns>
    public Task SetTrayTooltipAsync(string? tooltip)
    {
        var text = DesktopInput.Text(tooltip ?? "");
        return DispatchAsync(() =>
        {
            var tray = builder.Tray ?? throw new InvalidOperationException("No tray is configured.");
            switch (Native.TrySetTrayTooltip(text))
            {
                case null: throw new PlatformNotSupportedException("The native desktop adapter does not support changing the tray tooltip.");
                case false: throw new InvalidOperationException("Could not update the tray tooltip.");
                default: tray.Tip = text; break;
            }
        });
    }

    /// <summary>Replaces the configured tray menu.</summary>
    /// <param name="configure">Builds the new menu.</param>
    /// <returns>A task completed after the menu is installed.</returns>
    public Task SetTrayMenuAsync(Action<MenuBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var menu = new MenuBuilder();
        configure(menu);
        return DispatchAsync(() => InstallTrayMenu(menu));
    }

    /// <summary>Updates an identified tray item while retaining its callback.</summary>
    /// <param name="id">The item's stable ID.</param>
    /// <param name="label">New label, or null to leave it unchanged.</param>
    /// <param name="enabled">New enabled state, or null to leave it unchanged.</param>
    /// <param name="isChecked">New checkbox state, or null to leave it unchanged.</param>
    /// <returns>A task completed after the menu is installed.</returns>
    public Task UpdateTrayMenuItemAsync(string id, string? label = null, bool? enabled = null, bool? isChecked = null) =>
        DispatchAsync(() => InstallTrayMenu((builder.Tray ?? throw new InvalidOperationException("No tray is configured."))
            .Items.Updated(id, label, enabled, isChecked)));

    private void InstallTrayMenu(MenuBuilder menu)
    {
        var tray = builder.Tray ?? throw new InvalidOperationException("No tray is configured.");
        var status = Native.sp_tray(tray.Tip, tray.IconPath, menu.Labels);
        if (status == TrayStatus.Unavailable) throw new InvalidOperationException("Could not update the tray menu.");
        tray.Items = menu;
        trayActive = status == TrayStatus.Active;
    }
}
