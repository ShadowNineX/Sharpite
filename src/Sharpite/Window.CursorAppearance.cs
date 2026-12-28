using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>System cursor shape requested for the window's content area.</summary>
public enum WindowCursorIcon
{
    /// <summary>System arrow.</summary>
    Default,
    /// <summary>Precision crosshair.</summary>
    Crosshair,
    /// <summary>Pointing hand.</summary>
    Pointer,
    /// <summary>Move cursor.</summary>
    Move,
    /// <summary>Horizontal text selection.</summary>
    Text,
    /// <summary>Busy cursor.</summary>
    Wait,
    /// <summary>Help cursor.</summary>
    Help,
    /// <summary>Work in progress cursor.</summary>
    Progress,
    /// <summary>Action unavailable.</summary>
    NotAllowed,
    /// <summary>Context menu available.</summary>
    ContextMenu,
    /// <summary>Cell selection.</summary>
    Cell,
    /// <summary>Vertical text selection.</summary>
    VerticalText,
    /// <summary>Create an alias or shortcut.</summary>
    Alias,
    /// <summary>Copy item.</summary>
    Copy,
    /// <summary>Drop unavailable.</summary>
    NoDrop,
    /// <summary>Open hand.</summary>
    Grab,
    /// <summary>Closed hand.</summary>
    Grabbing,
    /// <summary>Scrolling in all directions.</summary>
    AllScroll,
    /// <summary>Zoom in.</summary>
    ZoomIn,
    /// <summary>Zoom out.</summary>
    ZoomOut,
    /// <summary>Resize toward the right.</summary>
    EastResize,
    /// <summary>Resize toward the top.</summary>
    NorthResize,
    /// <summary>Resize toward the upper-right.</summary>
    NorthEastResize,
    /// <summary>Resize toward the upper-left.</summary>
    NorthWestResize,
    /// <summary>Resize toward the bottom.</summary>
    SouthResize,
    /// <summary>Resize toward the lower-right.</summary>
    SouthEastResize,
    /// <summary>Resize toward the lower-left.</summary>
    SouthWestResize,
    /// <summary>Resize toward the left.</summary>
    WestResize,
    /// <summary>Resize horizontally.</summary>
    HorizontalResize,
    /// <summary>Resize vertically.</summary>
    VerticalResize,
    /// <summary>Resize between the upper-right and lower-left.</summary>
    NorthEastSouthWestResize,
    /// <summary>Resize between the upper-left and lower-right.</summary>
    NorthWestSouthEastResize,
    /// <summary>Resize a column.</summary>
    ColumnResize,
    /// <summary>Resize a row.</summary>
    RowResize
}

public sealed partial class WindowOptions
{
    internal bool WindowCursorIconChanges { get; private set; }
    internal bool WindowCursorVisibilityChanges { get; private set; }

    /// <summary>Allows a trusted local document to set its own window's native content cursor shape.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowCursorIconChanges()
    {
        WindowCursorIconChanges = true;
        return this;
    }

    /// <summary>Allows a trusted local document to hide or show the cursor over its own window.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowCursorVisibilityChanges()
    {
        WindowCursorVisibilityChanges = true;
        return this;
    }
}

public sealed partial class Window
{
    private Document? cursorIconDocument, cursorVisibilityDocument;
    private string? hostCursorIcon;
    private bool hostCursorVisible = true;

    /// <summary>Sets the native content cursor shape for this window.</summary>
    /// <param name="icon">The requested shape, or null to restore the normal cursor selected by the webview or desktop.</param>
    /// <returns>Whether the adapter accepted the request. Supported shapes vary by platform.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The cursor shape is undefined.</exception>
    public Task<bool> SetCursorIconAsync(WindowCursorIcon? icon)
    {
        if (icon is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(icon));
        var name = icon is { } shape ? DesktopMethod.CursorIconNames[(int)shape] : null;
        return app.OnUiAsync(() => ApplyCursorIcon(name, null));
    }

    /// <summary>Shows or hides the cursor over this window's content.</summary>
    /// <returns>Whether the adapter accepted the request.</returns>
    public Task<bool> SetCursorVisibleAsync(bool visible) => app.OnUiAsync(() => ApplyCursorVisibility(visible, null));

    private bool ApplyCursorIcon(string? name, Document? sender)
    {
        if (name is not null && Array.IndexOf(DesktopMethod.CursorIconNames, name) < 0)
            throw new ArgumentException("Unknown system cursor shape.", nameof(name));
        if (!app.IsCurrentWindow(this) || !SetNativeCursorIcon(name)) return false;
        cursorIconDocument = sender;
        if (sender is null) hostCursorIcon = name;
        return true;
    }

    private bool ApplyCursorVisibility(bool visible, Document? sender)
    {
        if (!app.IsCurrentWindow(this) || !SetNativeCursorVisibility(visible)) return false;
        cursorVisibilityDocument = sender;
        if (sender is null) hostCursorVisible = visible;
        return true;
    }

    private void RestoreDocumentCursorAppearance(Document? retiring)
    {
        if (retiring is null) return;
        if (ReferenceEquals(cursorIconDocument, retiring))
        {
            cursorIconDocument = null;
            SetNativeCursorIcon(hostCursorIcon);
        }
        if (ReferenceEquals(cursorVisibilityDocument, retiring))
        {
            cursorVisibilityDocument = null;
            SetNativeCursorVisibility(hostCursorVisible);
        }
    }

    private bool SetNativeCursorIcon(string? name)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return WindowsCursorAppearance.SetIcon(Id, name);
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return false;
        try { return Native.sp_window_set_cursor_icon(Id, name) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private bool SetNativeCursorVisibility(bool visible)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return WindowsCursorAppearance.SetVisible(Id, visible);
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return false;
        try { return Native.sp_window_set_cursor_visible(Id, visible ? 1 : 0) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_window_set_cursor_icon(int id, string? name);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_set_cursor_visible(int id, int visible);
}
