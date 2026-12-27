using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Reads whether this macOS system webview allows Safari Web Inspector access.</summary>
    /// <returns>The current setting, or null when the window or WebKit API is unavailable.</returns>
    public Task<bool?> GetMacWebInspectorAllowedAsync() => app.OnUiAsync(() =>
        CanUseMacWebInspector ? Native.MacWebInspectorGet(Id) : null);

    /// <summary>Sets whether this macOS system webview can be inspected from Safari's Develop menu.</summary>
    /// <param name="allowed">Whether to allow Safari Web Inspector access.</param>
    /// <returns>Whether WebKit accepted the requested setting.</returns>
    /// <remarks>Requires the macOS 13.3 or later system webview.</remarks>
    public Task<bool> SetMacWebInspectorAllowedAsync(bool allowed) => app.OnUiAsync(() =>
        CanUseMacWebInspector && Native.MacWebInspectorSet(Id, allowed));

    private bool CanUseMacWebInspector => OperatingSystem.IsMacOSVersionAtLeast(13, 3) && app.Backend == WebViewBackend.System;
}

internal static partial class Native
{
    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int sp_mac_web_inspector_get(int id);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int sp_mac_web_inspector_set(int id, int enabled);

    internal static bool? MacWebInspectorGet(int id)
    {
        try { return sp_mac_web_inspector_get(id) switch { 0 => false, 1 => true, _ => null }; }
        catch (EntryPointNotFoundException) { return null; }
    }

    internal static bool MacWebInspectorSet(int id, bool allowed)
    {
        try { return sp_mac_web_inspector_set(id, allowed ? 1 : 0) == 1; }
        catch (EntryPointNotFoundException) { return false; }
    }
}
