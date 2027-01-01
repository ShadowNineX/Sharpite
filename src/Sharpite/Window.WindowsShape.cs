namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Sets the binary drawing and input region of a top-level Windows window.</summary>
    /// <param name="rectangles">Rectangles in physical pixels relative to the upper-left outer window corner.
    /// Their union defines the region. Pass an empty list to restore a rectangular window.</param>
    /// <returns>True when Windows accepted the region or reset. False when the operation is unavailable.</returns>
    /// <remarks>The region uses fixed coordinates as the window is moved, resized or changes DPI.
    /// Clear the region before entering fullscreen to use the whole display. A shape can clip the native frame.
    /// Use a borderless window to draw controls inside the region.</remarks>
    public Task<bool> SetWindowsShapeAsync(IReadOnlyList<DesktopRect> rectangles)
    {
        ArgumentNullException.ThrowIfNull(rectangles);
        const int maxRectangles = 1024;
        const int maxCoordinate = 0x03ffffff;
        int count = rectangles.Count;
        if (count > maxRectangles)
            throw new ArgumentOutOfRangeException(nameof(rectangles), $"A window shape supports at most {maxRectangles} rectangles.");

        DesktopRect[] snapshot = new DesktopRect[count];
        for (int index = 0; index < count; index++)
        {
            DesktopRect? rectangle = rectangles[index];
            if (rectangle is not { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 } ||
                (long)rectangle.X + rectangle.Width > maxCoordinate || (long)rectangle.Y + rectangle.Height > maxCoordinate)
                throw new ArgumentException("Shape rectangles must have nonnegative origins and positive dimensions within the Windows region limits.", nameof(rectangles));
            snapshot[index] = rectangle;
        }

        return app.OnUiAsync(() => Native.Windows && WindowsHost.Find(Id)?.SetShape(snapshot) == true);
    }
}
