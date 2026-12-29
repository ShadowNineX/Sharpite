using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Named AppKit stacking levels for ordinary macOS windows.</summary>
public enum MacWindowLevel
{
    /// <summary>The standard window layer.</summary>
    Normal,
    /// <summary>The layer for floating palettes.</summary>
    Floating,
    /// <summary>The torn-off menu layer, which shares its native value with the floating layer.</summary>
    TornOffMenu,
    /// <summary>The modal panel layer. This level alone does not make the window modal.</summary>
    ModalPanel,
    /// <summary>The application main menu layer.</summary>
    MainMenu,
    /// <summary>The status window layer.</summary>
    Status,
    /// <summary>The pop-up menu layer.</summary>
    PopUpMenu,
    /// <summary>The screen saver layer.</summary>
    ScreenSaver
}

public sealed partial class WindowOptions
{
    internal MacWindowLevel? ConfiguredMacWindowLevel { get; private set; }

    /// <summary>Chooses the native stacking level before a macOS system window first opens.</summary>
    /// <param name="level">A named AppKit level, or null to leave the existing startup policy in effect.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>An explicit level takes precedence over startup always-on-top. Notch panels manage their own level.</remarks>
    public WindowOptions UseMacWindowLevel(MacWindowLevel? level)
    {
        if (level is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(level));
        ConfiguredMacWindowLevel = level;
        return this;
    }
}

public sealed partial class Window
{
    private readonly MacWindowLevel? macWindowLevel;
    internal bool ShouldApplyStartupTopmost => Options.Topmost && macWindowLevel is null;

    private bool PrepareMacWindowLevel()
    {
        if (macWindowLevel is not { } level) return false;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Configuring a native window level requires the macOS system webview.");
        if (IsMacNotch) throw new InvalidOperationException("A macOS notch panel manages its own window level.");
        try
        {
            if (Native.sp_mac_window_level_prepare(Id, (int)level) == 0)
                throw new InvalidOperationException("Could not prepare the macOS window level.");
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support macOS window level configuration.", ex);
        }
        return true;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_window_level_prepare(int id, int level);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_mac_window_level_cancel(int id);
}
