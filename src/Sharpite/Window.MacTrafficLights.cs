using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Logical top-left coordinates for AppKit's standard close, minimize and zoom buttons.</summary>
/// <param name="X">Distance from the window's left edge to the close button.</param>
/// <param name="Y">Distance from the window's top edge to the close button.</param>
public readonly record struct MacTrafficLightPosition(double X, double Y)
{
    internal void Validate()
    {
        if (!double.IsFinite(X) || !double.IsFinite(Y) || X < 0 || Y < 0)
            throw new ArgumentOutOfRangeException(nameof(MacTrafficLightPosition), "Supply finite, nonnegative window coordinates.");
    }
}

public sealed partial class WindowOptions
{
    internal MacTrafficLightPosition? MacTrafficLights { get; private set; }

    /// <summary>Configures custom placement of standard AppKit buttons before an eligible macOS window opens.</summary>
    /// <param name="position">The top-left position in the app content area, or null for the system placement.</param>
    /// <returns>This configuration.</returns>
    /// <remarks>Uses a full-size overlay with the title hidden when no title-bar style is explicitly configured.</remarks>
    public WindowOptions UseMacTrafficLightPosition(MacTrafficLightPosition? position)
    {
        position?.Validate();
        MacTrafficLights = position;
        return this;
    }
}

public sealed partial class Window
{
    /// <summary>Changes or resets the placement of standard AppKit window buttons in the content area.</summary>
    /// <param name="position">The top-left position in logical window points, or null to restore the installed controls.</param>
    /// <returns>Whether the native window accepted the request.</returns>
    public Task<bool> SetMacTrafficLightPositionAsync(MacTrafficLightPosition? position)
    {
        position?.Validate();
        return app.OnUiAsync(() => ApplyMacTrafficLightPosition(position));
    }

    private bool PrepareMacTrafficLights()
    {
        if (Options.MacTrafficLights is not { } position) return false;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("AppKit button placement requires the macOS system webview.");
        if (IsMacNotch || Options.Frameless)
            throw new InvalidOperationException("AppKit button placement requires a decorated macOS window.");
        try
        {
            if (Native.sp_mac_traffic_lights_prepare(Id, position.X, position.Y) == 0)
                throw new InvalidOperationException("Could not prepare the AppKit button position.");
            return true;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support AppKit button placement.", ex);
        }
    }

    private bool ApplyMacTrafficLightPosition(MacTrafficLightPosition? position)
    {
        if (!OperatingSystem.IsMacOS() || IsMacNotch || !app.IsCurrentWindow(this)) return false;
        try
        {
            return position is { } value ? Native.sp_mac_traffic_lights(Id, 1, value.X, value.Y) != 0
                : Native.sp_mac_traffic_lights(Id, 0, 0, 0) != 0;
        }
        catch (EntryPointNotFoundException) { return false; }
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_mac_traffic_lights_prepare(int id, double x, double y);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_mac_traffic_lights_cancel(int id);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_mac_traffic_lights(int id, int mode, double x, double y);
}
