using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class WindowOptions
{
    internal bool WindowCursorGrab { get; private set; }

    /// <summary>Allows a trusted local document to grab the cursor while its own window is active.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowCursorGrab()
    {
        WindowCursorGrab = true;
        return this;
    }
}

public sealed partial class Window
{
    private Document? cursorGrabDocument;

    /// <summary>Grabs or releases the cursor for the current foreground window.</summary>
    /// <param name="enabled">Whether to request the grab or release this window's grab.</param>
    /// <returns>Whether the native adapter accepted the request.</returns>
    /// <remarks>Windows confines the cursor to the client area. macOS holds it at its current position.</remarks>
    public Task<bool> SetCursorGrabAsync(bool enabled) => app.OnUiAsync(() => ApplyCursorGrab(enabled, null));

    private bool ApplyCursorGrab(bool enabled, Document? sender)
    {
        if (nativeChild is not null || IsMacNotch || !app.IsCurrentWindow(this)) return false;
        if (sender is not null && ReadCursorGrab() && !ReferenceEquals(cursorGrabDocument, sender)) return false;
        if (!SetNativeCursorGrab(enabled)) return false;
        cursorGrabDocument = enabled ? sender : null;
        return true;
    }

    private void ReleaseDocumentCursorGrab(Document? retiring)
    {
        if (retiring is null || !ReferenceEquals(cursorGrabDocument, retiring)) return;
        cursorGrabDocument = null;
        SetNativeCursorGrab(false);
    }

    private bool ReadCursorGrab()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return WindowsCursorConfinement.IsHeld(Id);
        if (!OperatingSystem.IsMacOS()) return false;
        try { return Native.sp_window_get_cursor_grab(Id) > 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private bool SetNativeCursorGrab(bool enabled)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return WindowsCursorConfinement.Set(Id, enabled ? 1 : 0);
        if (!OperatingSystem.IsMacOS()) return false;
        try { return Native.sp_window_set_cursor_grab(Id, enabled ? 1 : 0) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_set_cursor_grab(int id, int enabled);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_get_cursor_grab(int id);
}
