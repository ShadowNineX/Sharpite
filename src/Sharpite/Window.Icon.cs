namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Sets this window's Windows icon from an ICO file, or restores the application icon.</summary>
    /// <param name="path">ICO path relative to the application base directory, or null to restore the default.</param>
    /// <returns>Whether the icon was applied. Returns false on unsupported platforms or if the file cannot be loaded.</returns>
    public Task<bool> SetIconAsync(string? path = null)
    {
        if (path is not null) path = Path.GetFullPath(path, AppContext.BaseDirectory);
        return app.OnUiAsync(() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) &&
            WindowsHost.Find(Id)?.SetIcon(path) == true);
    }
}
