using System.Buffers.Binary;
using System.Numerics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Ole;

namespace Sharpite;

// Win32 clipboard memory is size checked, locked and unlocked around bounded reads.
internal static unsafe partial class WindowsClipboard // sonda-ignore: cs/unsafe-code
{
    private const uint Dib = (uint)CLIPBOARD_FORMAT.CF_DIB;
    private const uint DibV5 = (uint)CLIPBOARD_FORMAT.CF_DIBV5;

    internal static ClipboardImage? ReadImage()
    {
        if (!PInvoke.OpenClipboard(default)) throw new InvalidOperationException("The clipboard is unavailable.");
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000))
            {
                var png = PInvoke.RegisterClipboardFormat("PNG");
                if (png != 0 && ReadImageFormat(png, pngData: true) is { } image) return image;
            }
            return ReadImageFormat(DibV5) ?? ReadImageFormat(Dib);
        }
        finally { PInvoke.CloseClipboard(); }
    }

    internal static void WriteImage(ClipboardImage image) => WriteEntries([(DibV5, WindowsClipboardDib.Encode(image))]);

    private static ClipboardImage? ReadImageFormat(uint format, bool pngData = false)
    {
        var handle = PInvoke.GetClipboardData(format);
        if (handle.IsNull) return null;
        var memory = (HGLOBAL)(nint)handle;
        var size = PInvoke.GlobalSize(memory);
        var maximumSize = pngData ? WindowsClipboardPng.MaxInputSize : int.MaxValue;
        if (size == 0 || size > (nuint)maximumSize) return null;
        var data = PInvoke.GlobalLock(memory);
        if (data is null) throw new InvalidOperationException("The clipboard is unavailable.");
        try
        {
            var packed = new ReadOnlySpan<byte>(data, (int)size);
            return pngData && OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000)
                ? WindowsClipboardPng.Decode(packed)
                : WindowsClipboardDib.Decode(packed);
        }
        finally { PInvoke.GlobalUnlock(memory); }
    }
}

internal static class WindowsClipboardDib
{
    private const int InfoHeaderSize = 40;
    private const int V5HeaderSize = 124;
    private const uint Rgb = 0;
    private const uint Bitfields = 3;
    private const uint Red = 0x00ff0000;
    private const uint Green = 0x0000ff00;
    private const uint Blue = 0x000000ff;
    private const uint Alpha = 0xff000000;
    private const uint Srgb = 0x73524742;
    private const uint IntentImages = 4;

    internal static byte[] Encode(ClipboardImage image)
    {
        var pixels = image.Rgba.Span;
        var dib = new byte[checked(V5HeaderSize + pixels.Length)];
        var header = dib.AsSpan(0, V5HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(header, V5HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], image.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], -image.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], Bitfields);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], pixels.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], Red);
        BinaryPrimitives.WriteUInt32LittleEndian(header[44..], Green);
        BinaryPrimitives.WriteUInt32LittleEndian(header[48..], Blue);
        BinaryPrimitives.WriteUInt32LittleEndian(header[52..], Alpha);
        BinaryPrimitives.WriteUInt32LittleEndian(header[56..], Srgb);
        BinaryPrimitives.WriteUInt32LittleEndian(header[108..], IntentImages);

        var bitmap = dib.AsSpan(V5HeaderSize);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            bitmap[i] = pixels[i + 2];
            bitmap[i + 1] = pixels[i + 1];
            bitmap[i + 2] = pixels[i];
            bitmap[i + 3] = pixels[i + 3];
        }
        return dib;
    }

    internal static ClipboardImage? Decode(ReadOnlySpan<byte> packed)
    {
        if (packed.Length < InfoHeaderSize) return null;
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(packed);
        if (headerSize is not (InfoHeaderSize or 52 or 56 or 108 or V5HeaderSize) || headerSize > packed.Length)
            return null;

        var width = BinaryPrimitives.ReadInt32LittleEndian(packed[4..]);
        var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(packed[8..]);
        if (width <= 0 || signedHeight is 0 or int.MinValue ||
            BinaryPrimitives.ReadUInt16LittleEndian(packed[12..]) != 1)
            return null;
        var height = Math.Abs(signedHeight);
        if ((long)width * height > ClipboardImage.MaxByteCount / 4) return null;

        var bits = BinaryPrimitives.ReadUInt16LittleEndian(packed[14..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(packed[16..]);
        if (compression == Rgb ? bits is not (1 or 4 or 8 or 16 or 24 or 32)
            : compression != Bitfields || bits is not (16 or 32))
            return null;

        var tableOffset = compression == Bitfields && headerSize == InfoHeaderSize ? headerSize + 12 : headerSize;
        var colors = BinaryPrimitives.ReadUInt32LittleEndian(packed[32..]);
        if (bits <= 8)
        {
            var maximumColors = 1u << bits;
            if (colors > maximumColors) return null;
            if (colors == 0) colors = maximumColors;
        }
        var pixelOffset = tableOffset + (long)colors * 4;
        var stride = (int)(((long)width * bits + 31) / 32 * 4);
        if (pixelOffset + (long)stride * height > packed.Length) return null;

        if (bits <= 8)
        {
            var palette = packed[tableOffset..(int)pixelOffset];
            return DecodeIndexed(packed[(int)pixelOffset..], width, signedHeight, bits, stride, palette);
        }
        if (compression != Bitfields)
            return DecodeDirect(packed[(int)pixelOffset..], width, signedHeight, bits, stride,
                bits == 16 ? new Masks(0x7c00, 0x03e0, 0x001f, 0) : new Masks(Red, Green, Blue, 0));

        var masks = new Masks(BinaryPrimitives.ReadUInt32LittleEndian(packed[40..]),
            BinaryPrimitives.ReadUInt32LittleEndian(packed[44..]), BinaryPrimitives.ReadUInt32LittleEndian(packed[48..]),
            headerSize >= 56 ? BinaryPrimitives.ReadUInt32LittleEndian(packed[52..]) : 0);
        return masks.IsValid(bits) ? DecodeDirect(packed[(int)pixelOffset..], width, signedHeight, bits, stride, masks) : null;
    }

    private static ClipboardImage? DecodeIndexed(ReadOnlySpan<byte> bitmap, int width, int signedHeight, int bits,
        int stride, ReadOnlySpan<byte> palette)
    {
        var height = Math.Abs(signedHeight);
        var rgba = new byte[ClipboardImage.ByteCount(width, height)];
        for (int y = 0; y < height; y++)
        {
            var sourceY = signedHeight < 0 ? y : height - 1 - y;
            var source = bitmap.Slice(sourceY * stride, stride);
            var target = rgba.AsSpan(y * width * 4, width * 4);
            for (int x = 0; x < width; x++)
            {
                var index = bits switch
                {
                    1 => (source[x / 8] >> (7 - x % 8)) & 1,
                    4 => (source[x / 2] >> (x % 2 == 0 ? 4 : 0)) & 15,
                    _ => source[x]
                };
                var offset = index * 4;
                if (offset >= palette.Length) return null;
                target[x * 4] = palette[offset + 2];
                target[x * 4 + 1] = palette[offset + 1];
                target[x * 4 + 2] = palette[offset];
                target[x * 4 + 3] = 255;
            }
        }
        return ClipboardImage.FromOwned(width, height, rgba);
    }

    private static ClipboardImage DecodeDirect(ReadOnlySpan<byte> bitmap, int width, int signedHeight, int bits,
        int stride, Masks masks)
    {
        var height = Math.Abs(signedHeight);
        var rgba = new byte[ClipboardImage.ByteCount(width, height)];
        var red = new Component(masks.Red);
        var green = new Component(masks.Green);
        var blue = new Component(masks.Blue);
        var alpha = new Component(masks.Alpha);
        for (int y = 0; y < height; y++)
        {
            var sourceY = signedHeight < 0 ? y : height - 1 - y;
            var source = bitmap.Slice(sourceY * stride, stride);
            var target = rgba.AsSpan(y * width * 4, width * 4);
            for (int x = 0, offset = 0; x < width; x++, offset += bits / 8)
            {
                var pixel = bits switch
                {
                    16 => BinaryPrimitives.ReadUInt16LittleEndian(source[offset..]),
                    24 => (uint)(source[offset] | source[offset + 1] << 8 | source[offset + 2] << 16),
                    _ => BinaryPrimitives.ReadUInt32LittleEndian(source[offset..])
                };
                target[x * 4] = red.Read(pixel);
                target[x * 4 + 1] = green.Read(pixel);
                target[x * 4 + 2] = blue.Read(pixel);
                target[x * 4 + 3] = alpha.Read(pixel);
            }
        }
        return ClipboardImage.FromOwned(width, height, rgba);
    }

    private readonly record struct Masks(uint Red, uint Green, uint Blue, uint Alpha)
    {
        internal bool IsValid(int bits) =>
            (bits != 16 || (Red | Green | Blue | Alpha) <= ushort.MaxValue) &&
            Contiguous(Red) && Contiguous(Green) && Contiguous(Blue) && (Alpha == 0 || Contiguous(Alpha)) &&
            (Red & Green) == 0 && ((Red | Green) & Blue) == 0 && ((Red | Green | Blue) & Alpha) == 0;

        private static bool Contiguous(uint mask)
        {
            if (mask == 0) return false;
            var value = mask >> BitOperations.TrailingZeroCount(mask);
            return (value & ((ulong)value + 1)) == 0;
        }
    }

    private readonly struct Component(uint mask)
    {
        private readonly int shift = BitOperations.TrailingZeroCount(mask);
        private readonly uint maximum = mask >> BitOperations.TrailingZeroCount(mask);

        internal byte Read(uint pixel)
        {
            if (maximum == 0) return 255;
            var value = (pixel & mask) >> shift;
            return maximum == 255 ? (byte)value : (byte)(((ulong)value * 255 + maximum / 2) / maximum);
        }
    }
}
