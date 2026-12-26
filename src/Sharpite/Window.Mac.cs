namespace Sharpite;

/// <summary>AppKit material for a translucent macOS window backdrop.</summary>
public enum MacBackdropMaterial
{
    /// <summary>Keep AppKit's default material.</summary>
    Auto = -1,
    /// <summary>Keep AppKit's default material.</summary>
    Default = 0,
    /// <summary>Legacy light material. Prefer a semantic material.</summary>
    Light = 1,
    /// <summary>Legacy dark material. Prefer a semantic material.</summary>
    Dark = 2,
    /// <summary>Title bar material.</summary>
    TitleBar = 3,
    /// <summary>Selection material.</summary>
    Selection = 4,
    /// <summary>Menu material.</summary>
    Menu = 5,
    /// <summary>Popover material.</summary>
    Popover = 6,
    /// <summary>Sidebar material.</summary>
    Sidebar = 7,
    /// <summary>Header material.</summary>
    Header = 10,
    /// <summary>Sheet material.</summary>
    Sheet = 11,
    /// <summary>Window background material.</summary>
    WindowBackground = 12,
    /// <summary>HUD window material.</summary>
    HudWindow = 13,
    /// <summary>Fullscreen user interface material.</summary>
    FullScreenUi = 15,
    /// <summary>Tooltip material.</summary>
    ToolTip = 17,
    /// <summary>Content background material.</summary>
    ContentBackground = 18,
    /// <summary>Under-window background material.</summary>
    UnderWindowBackground = 21,
    /// <summary>Under-page background material.</summary>
    UnderPageBackground = 22
}

public sealed partial class WindowOptions
{
    internal MacBackdropMaterial MacMaterial;
    internal bool MacBinaryAssets;

    /// <summary>Opts this packaged WKWebView window into raw binary IPC uploads and replies.</summary>
    /// <param name="enabled">Use the private asset origin for binary transfers on macOS.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Allow same-origin fetches in your content security policy. The default on macOS is
    /// inline delivery. Remote pages and development servers always use inline delivery.</remarks>
    public WindowOptions UseMacBinaryAssets(bool enabled = true)
    {
        MacBinaryAssets = enabled;
        return this;
    }

    /// <summary>Selects the material used by a macOS blur backdrop.</summary>
    /// <param name="material">An AppKit material, or Default to retain AppKit's default.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Only applies when <see cref="Backdrop"/> is set to <see cref="WindowBackdrop.Blur"/>.</remarks>
    public WindowOptions MacTranslucentMaterial(MacBackdropMaterial material)
    {
        if (!Enum.IsDefined(material)) throw new ArgumentOutOfRangeException(nameof(material));
        MacMaterial = material;
        return this;
    }
}
