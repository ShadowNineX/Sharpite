namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool WindowsCaptionIconVisible { get; private set; } = true;

    /// <summary>Sets whether a top-level Windows 11 window initially draws its title bar icon.</summary>
    /// <param name="visible">True to draw the normal icon. False to draw a transparent icon.</param>
    /// <returns>These options.</returns>
    /// <remarks>The title bar keeps its icon space and system menu. Other platforms and native child windows ignore this option.</remarks>
    public WindowOptions UseWindowsCaptionIcon(bool visible)
    {
        WindowsCaptionIconVisible = visible;
        return this;
    }
}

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
