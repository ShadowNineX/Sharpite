using System.Buffers.Binary;

namespace Sharpite;

internal static class IcoPixels
{
    private const int HeaderSize = 6;
    private const int EntrySize = 16;
    private const int BitmapHeaderSize = 40;
    private const int MaxInputBytes = 16 * 1024 * 1024;
    internal static ReadOnlySpan<byte> Signature => [0, 0, 1, 0];

    private readonly record struct Frame(int Width, int Height, int Depth, int Offset, int Length, bool Png);

    internal static (int Width, int Height, byte[] Pixels) Decode(ReadOnlySpan<byte> ico)
    {
        if (ico.Length is < HeaderSize or > MaxInputBytes || !ico.StartsWith(Signature))
            throw new InvalidDataException("Input must be an ICO file up to 16 MiB.");
        int count = Read16(ico[4..]);
        int directoryEnd = HeaderSize + count * EntrySize;
        if (count == 0 || directoryEnd > ico.Length) throw new InvalidDataException("Invalid ICO directory.");

        Frame best = default;
        for (int i = 0; i < count; i++)
        {
            var entry = ico.Slice(HeaderSize + i * EntrySize, EntrySize);
            uint length = Read32(entry[8..]);
            uint offset = Read32(entry[12..]);
            if (entry[3] != 0 || offset < directoryEnd || offset > ico.Length || length == 0 || length > ico.Length - offset)
                throw new InvalidDataException("Invalid ICO frame range.");
            int width = entry[0] == 0 ? 256 : entry[0];
            int height = entry[1] == 0 ? 256 : entry[1];
            var bytes = ico.Slice((int)offset, (int)length);
            bool png = bytes.StartsWith(PngPixels.Signature);
            int depth = png ? PngPixels.GetSupportedColorDepth(bytes) : BitmapDepth(bytes);
            if (depth > best.Depth || (depth == best.Depth && depth != 0 && width * height > best.Width * best.Height))
                best = new(width, height, depth, (int)offset, (int)length, png);
        }
        if (best.Depth == 0) throw new InvalidDataException("The ICO file has no supported PNG or bitmap frame.");
        var selected = ico.Slice(best.Offset, best.Length);
        return (best.Width, best.Height, best.Png ? DecodePng(selected, best) : DecodeBitmap(selected, best));
    }

    private static byte[] DecodePng(ReadOnlySpan<byte> png, Frame frame)
    {
        if (BinaryPrimitives.ReadUInt32BigEndian(png[16..]) != frame.Width ||
            BinaryPrimitives.ReadUInt32BigEndian(png[20..]) != frame.Height)
            throw new InvalidDataException("The ICO directory and PNG dimensions differ.");
        return PngPixels.Decode(png).Pixels;
    }

    private static int BitmapDepth(ReadOnlySpan<byte> bitmap)
    {
        if (bitmap.Length < BitmapHeaderSize || Read32(bitmap) != BitmapHeaderSize ||
            Read16(bitmap[12..]) != 1 || Read32(bitmap[16..]) != 0)
            return 0;
        int depth = Read16(bitmap[14..]);
        uint colorsUsed = Read32(bitmap[32..]);
        return depth switch
        {
            1 or 4 or 8 when colorsUsed <= 1u << depth => depth,
            16 or 24 or 32 when colorsUsed == 0 => depth,
            _ => 0,
        };
    }

    private static byte[] DecodeBitmap(ReadOnlySpan<byte> bitmap, Frame frame)
    {
        var (width, height, depth, _, _, _) = frame;
        if (Read32(bitmap[4..]) != width || Read32(bitmap[8..]) != height * 2)
            throw new InvalidDataException("The ICO directory and bitmap dimensions differ.");

        // Both bottom-up planes have rows padded to a DWORD boundary.
        int stride = ((width * depth + 31) / 32) * 4;
        int maskStride = ((width + 31) / 32) * 4;
        int colors = depth < 16 ? (int)Read32(bitmap[32..]) : 0;
        if (depth < 16 && colors == 0) colors = 1 << depth;
        int pixelStart = BitmapHeaderSize + colors * 4;
        int maskStart = pixelStart + height * stride;
        if (bitmap.Length != maskStart + height * maskStride)
            throw new InvalidDataException("The ICO bitmap or transparency mask is incomplete.");
        var pixels = new byte[width * height * 4];
        bool hasAlpha = false;
        for (int y = 0; y < height; y++)
        {
            int row = pixelStart + (height - 1 - y) * stride;
            for (int x = 0; x < width; x++)
            {
                int destination = (y * width + x) * 4;
                if (depth < 16)
                {
                    int bit = x * depth;
                    int entry = (bitmap[row + bit / 8] >> (8 - depth - bit % 8)) & ((1 << depth) - 1);
                    if (entry >= colors) throw new InvalidDataException("Invalid ICO bitmap palette index.");
                    CopyBgr(bitmap[(BitmapHeaderSize + entry * 4)..], pixels.AsSpan(destination));
                }
                else if (depth == 16)
                {
                    int value = Read16(bitmap[(row + x * 2)..]);
                    pixels[destination] = ExpandFiveBits(value >> 10);
                    pixels[destination + 1] = ExpandFiveBits(value >> 5);
                    pixels[destination + 2] = ExpandFiveBits(value);
                }
                else
                {
                    var source = bitmap[(row + x * (depth / 8))..];
                    CopyBgr(source, pixels.AsSpan(destination));
                    if (depth == 32)
                    {
                        pixels[destination + 3] = source[3];
                        hasAlpha |= source[3] != 0;
                    }
                }
            }
        }
        if (!hasAlpha) ApplyMask(bitmap[maskStart..], maskStride, width, height, pixels);
        return pixels;
    }

    private static void CopyBgr(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        destination[0] = source[2];
        destination[1] = source[1];
        destination[2] = source[0];
    }

    private static byte ExpandFiveBits(int value) => (byte)(((value & 31) * 255 + 15) / 31);

    private static void ApplyMask(ReadOnlySpan<byte> mask, int stride, int width, int height, Span<byte> pixels)
    {
        for (int y = 0; y < height; y++)
        {
            int row = (height - 1 - y) * stride;
            for (int x = 0; x < width; x++)
                pixels[(y * width + x) * 4 + 3] = (mask[row + x / 8] & (0x80 >> (x % 8))) == 0 ? (byte)255 : (byte)0;
        }
    }

    private static ushort Read16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint Read32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
}
