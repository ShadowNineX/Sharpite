using System.Runtime.InteropServices;

namespace Sharpite;

/// <summary>Positions a normal window relative to a display work area or to the application's tray icon.</summary>
public enum WindowAnchor
{
    /// <summary>The top-left corner of the current work area.</summary>
    TopLeft,
    /// <summary>The center of the work area's top edge.</summary>
    TopCenter,
    /// <summary>The top-right corner of the current work area.</summary>
    TopRight,
    /// <summary>The center of the work area's left edge.</summary>
    LeftCenter,
    /// <summary>The center of the current work area.</summary>
    Center,
    /// <summary>The center of the work area's right edge.</summary>
    RightCenter,
    /// <summary>The bottom-left corner of the current work area.</summary>
    BottomLeft,
    /// <summary>The center of the work area's bottom edge.</summary>
    BottomCenter,
    /// <summary>The bottom-right corner of the current work area.</summary>
    BottomRight,
    /// <summary>Start at the icon's left edge, on its upper side when there is room.</summary>
    TrayLeft,
    /// <summary>Start at the icon's right edge, on its upper side when there is room.</summary>
    TrayRight,
    /// <summary>Center horizontally on the tray icon, on its upper side when there is room.</summary>
    TrayCenter,
    /// <summary>Start below the tray icon's left edge.</summary>
    TrayBottomLeft,
    /// <summary>Start below the tray icon's right edge.</summary>
    TrayBottomRight,
    /// <summary>Center horizontally below the tray icon.</summary>
    TrayBottomCenter,
    /// <summary>Center adjacent to the tray icon on the side facing into the work area.</summary>
    Tray
}

// Matches sp_placement_rect and sp_placement_info. All fields are desktop coordinates in the same units.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PlacementRect(int X, int Y, int Width, int Height)
{
    internal long Right => (long)X + Width;
    internal long Bottom => (long)Y + Height;
    internal long CenterX => (long)X + Width / 2;
    internal long CenterY => (long)Y + Height / 2;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PlacementGeometry(PlacementRect Work, PlacementRect Icon, int Width, int Height, int OffsetX, int OffsetY);

internal static class WindowPositioner
{
    internal static bool UsesTray(WindowAnchor anchor) => anchor >= WindowAnchor.TrayLeft;

    internal static (int X, int Y) Locate(WindowAnchor anchor, PlacementGeometry geometry, bool constrain)
    {
        var (work, icon, width, height, offsetX, offsetY) = geometry;
        var (x, y) = UsesTray(anchor) ? ByTray(anchor, work, icon, width, height) : InWorkArea(anchor, work, width, height);
        if (constrain)
        {
            x = Math.Clamp(x, work.X, Math.Max(work.X, work.Right - width));
            y = Math.Clamp(y, work.Y, Math.Max(work.Y, work.Bottom - height));
        }
        return (checked((int)(x + offsetX)), checked((int)(y + offsetY)));
    }

    private static (long X, long Y) InWorkArea(WindowAnchor anchor, PlacementRect work, int width, int height)
    {
        var x = anchor switch
        {
            WindowAnchor.TopLeft or WindowAnchor.LeftCenter or WindowAnchor.BottomLeft => work.X,
            WindowAnchor.TopRight or WindowAnchor.RightCenter or WindowAnchor.BottomRight => work.Right - width,
            _ => (long)work.X + (work.Width - width) / 2
        };
        var y = anchor switch
        {
            WindowAnchor.TopLeft or WindowAnchor.TopCenter or WindowAnchor.TopRight => work.Y,
            WindowAnchor.BottomLeft or WindowAnchor.BottomCenter or WindowAnchor.BottomRight => work.Bottom - height,
            _ => (long)work.Y + (work.Height - height) / 2
        };
        return (x, y);
    }

    private static (long X, long Y) ByTray(WindowAnchor anchor, PlacementRect work, PlacementRect icon, int width, int height)
    {
        if (anchor == WindowAnchor.Tray) return Inward(work, icon, width, height);
        long x = anchor switch
        {
            WindowAnchor.TrayLeft or WindowAnchor.TrayBottomLeft => icon.X,
            WindowAnchor.TrayRight or WindowAnchor.TrayBottomRight => icon.Right,
            _ => (long)icon.X + (icon.Width - width) / 2
        };
        long above = (long)icon.Y - height;
        bool below = anchor is WindowAnchor.TrayBottomLeft or WindowAnchor.TrayBottomRight or WindowAnchor.TrayBottomCenter;
        return (x, below || above < work.Y ? icon.Bottom : above);
    }

    private static (long X, long Y) Inward(PlacementRect work, PlacementRect icon, int width, int height)
    {
        long centerX = (long)icon.X + (icon.Width - width) / 2;
        long centerY = (long)icon.Y + (icon.Height - height) / 2;
        if (icon.Bottom <= work.Y) return (centerX, icon.Bottom);
        if (icon.Y >= work.Bottom) return (centerX, (long)icon.Y - height);
        if (icon.Right <= work.X) return (icon.Right, centerY);
        if (icon.X >= work.Right) return ((long)icon.X - width, centerY);

        // Overflow panels may put the icon inside the work area. Prefer the side facing its center.
        long top = Math.Abs(icon.CenterY - work.Y), bottom = Math.Abs(work.Bottom - icon.CenterY);
        long left = Math.Abs(icon.CenterX - work.X), right = Math.Abs(work.Right - icon.CenterX);
        if (Math.Min(top, bottom) <= Math.Min(left, right))
            return (centerX, top <= bottom ? icon.Bottom : (long)icon.Y - height);
        return (left <= right ? icon.Right : (long)icon.X - width, centerY);
    }
}
