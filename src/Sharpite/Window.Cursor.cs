using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>A pointer location in the desktop coordinates used by the display API.</summary>
/// <param name="X">Desktop X coordinate.</param>
/// <param name="Y">Desktop Y coordinate.</param>
public readonly record struct DesktopCursorPosition(double X, double Y);

public sealed partial class SharpiteApp
{
    internal bool IsCurrentWindow(Window window) =>
        windows.TryGetValue(window.Id, out var currentWindow) && ReferenceEquals(window, currentWindow);
}

public sealed partial class WindowOptions
{
    internal bool CursorPositionRead { get; private set; }
    internal bool WindowCursorMoves { get; private set; }

    /// <summary>Allows the trusted local page to read the desktop pointer position.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowCursorPositionRead()
    {
        CursorPositionRead = true;
        return this;
    }

    /// <summary>Allows the trusted local page to move the pointer within its own active window.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowCursorPositionChanges()
    {
        WindowCursorMoves = true;
        return this;
    }
}

public sealed partial class Window
{
    /// <summary>Reads the pointer location in the desktop coordinates used by the display API.</summary>
    /// <returns>The location, or null when the window or desktop does not support a read.</returns>
    public Task<DesktopCursorPosition?> GetCursorPositionAsync() => app.OnUiAsync(ReadCursorPosition);

    /// <summary>Moves the pointer within this active window's content area.</summary>
    /// <param name="x">Logical coordinate from the left of the content area.</param>
    /// <param name="y">Logical coordinate from the top of the content area.</param>
    /// <returns>Whether the adapter confirmed the move.</returns>
    /// <remarks>The pointer must already be inside this window. Native Wayland returns false.</remarks>
    public Task<bool> SetCursorPositionAsync(double x, double y) => app.OnUiAsync(() => ApplyCursorPosition(x, y));

    private DesktopCursorPosition? ReadCursorPosition()
    {
        if (!app.IsCurrentWindow(this)) return null;
        if (Native.Windows)
            return WindowsCursor.TryGetPosition(out double x, out double y) ? new(x, y) : null;
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return null;
        try { return Native.sp_cursor_position(out double x, out double y) != 0 ? new(x, y) : null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    private bool ApplyCursorPosition(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 ||
            nativeChild is not null || !app.IsCurrentWindow(this)) return false;
        if (Native.Windows) return WindowsCursor.Move(Id, x, y);
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;
        try { return Native.sp_window_move_cursor(Id, x, y) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_cursor_position(out double x, out double y);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_move_cursor(int id, double x, double y);
}
