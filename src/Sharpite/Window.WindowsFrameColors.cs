namespace Sharpite;

/// <summary>An opaque color for a native Windows frame.</summary>
/// <param name="Red">The red channel.</param>
/// <param name="Green">The green channel.</param>
/// <param name="Blue">The blue channel.</param>
public readonly record struct WindowsFrameColor(byte Red, byte Green, byte Blue)
{
    internal uint ColorRef => Red | (uint)Green << 8 | (uint)Blue << 16;
}

/// <summary>Native caption, caption text and border colors for one window state.</summary>
/// <param name="Caption">The caption color, or null for the system default.</param>
/// <param name="Text">The caption text color, or null for the system default.</param>
/// <param name="Border">The window border color, or null for the system default.</param>
public sealed record WindowsFrameColors(WindowsFrameColor? Caption = null, WindowsFrameColor? Text = null,
    WindowsFrameColor? Border = null);

/// <summary>Optional colors for the active and inactive native Windows frame in both appearance modes.</summary>
/// <param name="LightActive">Colors for an active window with a light frame.</param>
/// <param name="LightInactive">Colors for an inactive window with a light frame.</param>
/// <param name="DarkActive">Colors for an active window with a dark frame.</param>
/// <param name="DarkInactive">Colors for an inactive window with a dark frame.</param>
public sealed record WindowsFramePalette(WindowsFrameColors? LightActive = null, WindowsFrameColors? LightInactive = null,
    WindowsFrameColors? DarkActive = null, WindowsFrameColors? DarkInactive = null)
{
    internal WindowsFrameColors? Select(bool dark, bool active) => (dark, active) switch
    {
        (false, true) => LightActive,
        (false, false) => LightInactive,
        (true, true) => DarkActive,
        (true, false) => DarkInactive
    };
}

public sealed partial class WindowOptions
{
    internal WindowsFramePalette? WindowsPalette { get; private set; }

    /// <summary>Configures custom colors for the native window frame on Windows 11.</summary>
    /// <param name="palette">The frame colors, or null to leave the system colors in use.</param>
    /// <returns>These options.</returns>
    /// <remarks>The palette applies to the decorated native frame. High contrast takes precedence.</remarks>
    public WindowOptions UseWindowsFrameColors(WindowsFramePalette? palette)
    {
        WindowsPalette = palette;
        return this;
    }
}

public sealed partial class Window
{
    /// <summary>Changes or resets the native frame palette of a decorated Windows 11 window.</summary>
    /// <param name="palette">The new colors, or null to reset the caption, text and border to the system defaults.</param>
    /// <returns>True when DWM accepted all three attributes. False when the native frame or color controls are unavailable.</returns>
    /// <remarks>High contrast and the effective light or dark frame theme determine which colors apply.</remarks>
    public Task<bool> SetWindowsFrameColorsAsync(WindowsFramePalette? palette) => app.OnUiAsync(() =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && WindowsHost.Find(Id)?.SetFramePalette(palette) == true);
}
