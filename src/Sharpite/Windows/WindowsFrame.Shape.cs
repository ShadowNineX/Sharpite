using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Graphics.Gdi;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal sealed partial class WindowsFrame
{
    private bool changingShape;

    internal bool SetShape(ReadOnlySpan<DesktopRect> rectangles)
    {
        var target = Handle;
        if (target.IsNull || IsNativeChild || CompositionMask || changingShape) return false;

        changingShape = true;
        HRGN region = default;
        try
        {
            if (!rectangles.IsEmpty)
            {
                region = PInvoke.CreateRectRgn(0, 0, 0, 0);
                if ((nint)region == 0) return false;
                foreach (DesktopRect rectangle in rectangles)
                {
                    HRGN part = PInvoke.CreateRectRgn(rectangle.X, rectangle.Y,
                        rectangle.X + rectangle.Width, rectangle.Y + rectangle.Height);
                    if ((nint)part == 0) return false;
                    try
                    {
                        if ((int)PInvoke.CombineRgn(region, region, part, RGN_COMBINE_MODE.RGN_OR) == 0) return false;
                    }
                    finally { PInvoke.DeleteObject((HGDIOBJ)part); }
                }
            }

            if (PInvoke.SetWindowRgn(target, region, PInvoke.IsWindowVisible(target)) == 0) return false;
            region = default; // Windows owns the region after a successful call.
            return WindowsHost.Find(target) == this;
        }
        finally
        {
            if ((nint)region != 0) PInvoke.DeleteObject((HGDIOBJ)region);
            changingShape = false;
        }
    }
}
