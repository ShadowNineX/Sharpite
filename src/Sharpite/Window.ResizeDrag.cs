using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Edge or corner used to start a native interactive resize.</summary>
public enum WindowResizeEdge
{
    /// <summary>Left edge.</summary>
    Left = 1,
    /// <summary>Right edge.</summary>
    Right = 2,
    /// <summary>Top edge.</summary>
    Top = 4,
    /// <summary>Top-left corner.</summary>
    TopLeft = 5,
    /// <summary>Top-right corner.</summary>
    TopRight = 6,
    /// <summary>Bottom edge.</summary>
    Bottom = 8,
    /// <summary>Bottom-left corner.</summary>
    BottomLeft = 9,
    /// <summary>Bottom-right corner.</summary>
    BottomRight = 10
}

public sealed partial class WindowOptions
{
    internal bool WindowResizeDragging { get; private set; }

    /// <summary>Allows a trusted local document to initiate a native resize from its own pressed pointer.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions AllowWindowResizeDragging()
    {
        WindowResizeDragging = true;
        return this;
    }
}

public sealed partial class Window
{
    /// <summary>Requests a native interactive resize from the chosen edge while the user holds the primary button.</summary>
    /// <param name="edge">The edge or corner to resize.</param>
    /// <returns>Whether the platform accepted the request. The window manager completes the gesture.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The edge is undefined.</exception>
    public Task<bool> StartResizeDraggingAsync(WindowResizeEdge edge)
    {
        if (!Enum.IsDefined(edge)) throw new ArgumentOutOfRangeException(nameof(edge));
        return app.OnUiAsync(() => StartResizeDragging(edge));
    }

    internal static WindowResizeEdge ParseResizeEdge(string edge) => edge switch
    {
        "left" => WindowResizeEdge.Left,
        "right" => WindowResizeEdge.Right,
        "top" => WindowResizeEdge.Top,
        "topLeft" => WindowResizeEdge.TopLeft,
        "topRight" => WindowResizeEdge.TopRight,
        "bottom" => WindowResizeEdge.Bottom,
        "bottomLeft" => WindowResizeEdge.BottomLeft,
        "bottomRight" => WindowResizeEdge.BottomRight,
        _ => throw new ArgumentException("Unknown window resize edge.", nameof(edge))
    };

    private bool StartResizeDragging(WindowResizeEdge edge)
    {
        if (nativeChild is not null || !app.IsCurrentWindow(this)) return false;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
            return WindowsResizeDrag.TryStart(Id, (int)edge);
        if (!OperatingSystem.IsLinux()) return false;
        try { return Native.sp_window_start_resize_drag(Id, (int)edge) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_start_resize_drag(int id, int edge);
}
