using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_chromium_wayland();
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_chromium_scale(int id);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void sp_chromium_cursor(int id, string name);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_chromium_paint(int id, int fullWidth, int fullHeight,
        int x, int y, int width, int height, ReadOnlySpan<byte> bytes, int length);
}

// CEF transmits a tightly packed BGRA rectangle. GTK copies it into the window's backing image.
internal readonly record struct WaylandSurface(int FullWidth, int FullHeight, int X, int Y, int Width, int Height)
{
    internal static WaylandSurface Parse(int fullWidth, string text, int length)
    {
        Span<Range> fields = stackalloc Range[6];
        var header = text.AsSpan();
        if (header.Split(fields, ' ') != 5) throw new InvalidDataException("Invalid Chromium tile header.");
        Span<int> values = stackalloc int[5];
        for (int i = 0; i < values.Length; i++)
            if (!int.TryParse(header[fields[i]], NumberStyles.None, CultureInfo.InvariantCulture, out values[i]))
                throw new InvalidDataException("Invalid Chromium tile dimension.");
        var tile = new WaylandSurface(fullWidth, values[0], values[1], values[2], values[3], values[4]);
        if (fullWidth <= 0 || tile.FullHeight <= 0 || (long)fullWidth * tile.FullHeight > 64L * 1024 * 1024 ||
            tile.Width <= 0 || tile.Height <= 0 || tile.X > fullWidth - tile.Width || tile.Y > tile.FullHeight - tile.Height ||
            length > BrowserPacket.MaxAsset || (long)tile.Width * tile.Height * 4 != length)
            throw new InvalidDataException("Invalid Chromium tile bounds.");
        return tile;
    }

    internal static void Receive(BrowserPacket packet)
    {
        if (packet.Command == BrowserCommand.Cursor)
        {
            if (packet.Text.Length is 0 or > 64 || packet.Text.Any(c => !char.IsAsciiLetter(c) && c != '-'))
                throw new InvalidDataException("Invalid cursor name.");
            Native.sp_chromium_cursor(packet.WindowId, packet.Text);
            return;
        }

        var tile = Parse(packet.Number, packet.Text, packet.Data.Length);
        if (Native.sp_chromium_paint(packet.WindowId, tile.FullWidth, tile.FullHeight, tile.X, tile.Y,
            tile.Width, tile.Height, packet.Data, packet.Data.Length) == 0)
            throw new InvalidOperationException("The Wayland window could not accept a Chromium frame.");
    }
}
