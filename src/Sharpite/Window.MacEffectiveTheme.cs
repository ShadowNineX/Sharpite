using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool MacWindowThemeRead { get; private set; }

    /// <summary>Allows a trusted local page to read its own native macOS window appearance.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowMacWindowThemeRead()
    {
        MacWindowThemeRead = true;
        return this;
    }
}

public sealed partial class Window
{
    /// <summary>Reads the effective AppKit appearance of this window, including any inherited appearance.</summary>
    /// <returns>The light or dark appearance, <see cref="SystemTheme.Unknown"/> if it cannot be classified, or null when unavailable.</returns>
    public Task<SystemTheme?> GetMacEffectiveThemeAsync() => app.OnUiAsync(ReadMacEffectiveTheme);

    private SystemTheme? ReadMacEffectiveTheme()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(10, 14) || app.Backend != WebViewBackend.System ||
            !app.IsCurrentWindow(this)) return null;
        try
        {
            return Native.sp_mac_window_effective_theme(Id) switch
            {
                0 => SystemTheme.Light,
                1 => SystemTheme.Dark,
                -1 => SystemTheme.Unknown,
                _ => null
            };
        }
        catch (EntryPointNotFoundException) { return null; }
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_window_effective_theme(int id);
}
