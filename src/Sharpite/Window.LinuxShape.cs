using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Sets the binary drawing and input region of a borderless GTK 3 window on X11.</summary>
    /// <param name="rectangles">Rectangles in logical pixels relative to the window's upper-left corner.
    /// Their union defines the region. Pass an empty list to restore a rectangular window.</param>
    /// <returns>True when the X11 adapter applies the shape or reset. False when the operation is unavailable.</returns>
    /// <remarks>The shape keeps its logical coordinates as the window is resized. Scaled rectangle edges must fit
    /// in signed 16-bit X11 coordinates. Clear the region before entering fullscreen to use the whole display.</remarks>
    public Task<bool> SetLinuxShapeAsync(IReadOnlyList<DesktopRect> rectangles)
    {
        ArgumentNullException.ThrowIfNull(rectangles);
        const int maxRectangles = 1024;
        int count = rectangles.Count;
        if (count > maxRectangles)
            throw new ArgumentOutOfRangeException(nameof(rectangles), $"A window shape supports at most {maxRectangles} rectangles.");

        int[] coordinates = new int[count * 4];
        for (int index = 0; index < count; index++)
        {
            DesktopRect? rectangle = rectangles[index];
            if (rectangle is not { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 } ||
                (long)rectangle.X + rectangle.Width > short.MaxValue || (long)rectangle.Y + rectangle.Height > short.MaxValue)
                throw new ArgumentException("Shape rectangles must have nonnegative origins and positive dimensions within the X11 region limits.", nameof(rectangles));

            int offset = index * 4;
            coordinates[offset] = rectangle.X;
            coordinates[offset + 1] = rectangle.Y;
            coordinates[offset + 2] = rectangle.Width;
            coordinates[offset + 3] = rectangle.Height;
        }

        return app.OnUiAsync(() =>
        {
            if (!OperatingSystem.IsLinux() || app.Backend != WebViewBackend.System || !app.IsCurrentWindow(this)) return false;
            try { return Native.sp_linux_set_window_shape(Id, coordinates, (nuint)count) != 0; }
            catch (EntryPointNotFoundException) { return false; }
        });
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_linux_set_window_shape(int id, [In] int[] coordinates, nuint count);
}
