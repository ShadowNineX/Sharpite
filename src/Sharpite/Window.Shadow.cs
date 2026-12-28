using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool? MacWindowShadow { get; private set; }
    internal bool? WindowsWindowShadow { get; private set; }
    internal bool WindowShadowChanges { get; private set; }

    /// <summary>Sets the native AppKit window shadow before the window opens.</summary>
    /// <param name="enabled">Whether to show a shadow, or null to leave the system default.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions UseMacWindowShadow(bool? enabled)
    {
        MacWindowShadow = enabled;
        return this;
    }

    /// <summary>Sets the Win32 frame shadow policy before the window opens.</summary>
    /// <param name="enabled">Whether an undecorated window should use its system shadow frame, or null for the default.</param>
    /// <returns>This configuration.</returns>
    public WindowOptions UseWindowsWindowShadow(bool? enabled)
    {
        WindowsWindowShadow = enabled;
        return this;
    }

    /// <summary>Allows a trusted local document to read and change its own native window shadow.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowShadowChanges()
    {
        WindowShadowChanges = true;
        return this;
    }
}

public sealed partial class Window
{
    /// <summary>Reads the native window shadow policy.</summary>
    /// <returns>The native setting, or null when unavailable.</returns>
    public Task<bool?> GetShadowAsync() => app.OnUiAsync(ReadShadow);

    /// <summary>Changes the native window shadow policy on Windows or macOS.</summary>
    /// <returns>Whether the native window applied the request.</returns>
    public Task<bool> SetShadowAsync(bool enabled) => app.OnUiAsync(() => ApplyShadow(enabled));

    private bool PrepareMacWindowShadow()
    {
        if (Options.MacWindowShadow is not { } enabled) return false;
        if (!OperatingSystem.IsMacOS() || app.Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("The startup shadow setting requires the macOS system webview.");
        if (IsMacNotch) throw new InvalidOperationException("A macOS notch panel manages its own shadow.");
        try
        {
            if (Native.sp_window_shadow_prepare(Id, enabled ? 1 : 0) == 0)
                throw new InvalidOperationException("Could not prepare the macOS window shadow.");
            return true;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support window shadows.", ex);
        }
    }

    private bool? ReadShadow()
    {
        if (!app.IsCurrentWindow(this)) return null;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return WindowsHost.Find(Id)?.Shadow;
        if (!OperatingSystem.IsMacOS() || IsMacNotch) return null;
        try
        {
            return Native.sp_window_get_shadow(Id) switch { 0 => false, 1 => true, _ => null };
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    private bool ApplyShadow(bool enabled)
    {
        if (!app.IsCurrentWindow(this)) return false;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return WindowsHost.Find(Id)?.SetShadow(enabled) == true;
        if (!OperatingSystem.IsMacOS() || IsMacNotch) return false;
        try { return Native.sp_window_set_shadow(Id, enabled ? 1 : 0) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_shadow_prepare(int id, int enabled);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_window_shadow_cancel(int id);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_get_shadow(int id);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_set_shadow(int id, int enabled);
}
