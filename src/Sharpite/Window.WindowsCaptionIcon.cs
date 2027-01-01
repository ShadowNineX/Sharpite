namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Shows or hides the icon drawn in the Windows 11 title bar.</summary>
    /// <param name="visible">True to draw the normal small icon. False to draw a transparent icon.</param>
    /// <returns>True when the change was applied to a top-level Windows 11 window.</returns>
    /// <remarks>The title bar keeps its icon space and system menu. The large icon and the standard small
    /// icon lookup still return the app's icons. Windows callers using the alternate small-icon lookup
    /// can receive the transparent icon while the caption icon is hidden.</remarks>
    public Task<bool> SetWindowsCaptionIconVisibleAsync(bool visible) => app.OnUiAsync(() =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
        WindowsHost.Find(Id)?.SetCaptionIconVisible(visible) == true);
}
