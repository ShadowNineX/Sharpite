using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;

namespace Sharpite;

internal sealed unsafe partial class WindowsFrame // sonda-ignore: cs/unsafe-code -- FillRect borrows the client rectangle during the call.
{
    private COLORREF? clientBackgroundColor;

    internal bool SetClientBackground(byte red, byte green, byte blue)
    {
        if (Handle.IsNull || CompositionMask || !InvalidateClient((nint)Handle, 0, true)) return false;
        clientBackgroundColor = (COLORREF)(uint)(red | (green << 8) | (blue << 16));
        return true;
    }

    private bool TryPaintClientBackground(HDC dc)
    {
        if (clientBackgroundColor is not { } color || !PInvoke.GetClientRect(Handle, out var area)) return false;
        var brush = PInvoke.CreateSolidBrush(color);
        if ((nint)brush == 0) return false;
        try { return PInvoke.FillRect(dc, &area, brush) != 0; }
        finally { PInvoke.DeleteObject((HGDIOBJ)brush); }
    }

    [LibraryImport("user32.dll", EntryPoint = "InvalidateRect")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InvalidateClient(nint window, nint rectangle, [MarshalAs(UnmanagedType.Bool)] bool erase);
}
