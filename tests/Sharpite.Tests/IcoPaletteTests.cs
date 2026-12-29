using System.Buffers.Binary;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks original fixtures for indexed and packed Windows icon images.</summary>
public sealed class IcoPaletteTests
{
    private static readonly byte[] Palette = [30, 20, 10, 7, 60, 50, 40, 9];

    /// <summary>Unpacks palette indices, ignores palette padding and applies the per-pixel transparency mask.</summary>
    [Theory]
    [InlineData(1, 0xA0, 0x00)]
    [InlineData(4, 0x10, 0x10)]
    [InlineData(8, 0x01, 0x00)]
    public void ReadsPackedPaletteFrames(int depth, int firstByte, int secondByte)
    {
        byte[] raster = [(byte)firstByte, (byte)secondByte, depth == 8 ? (byte)1 : (byte)0, 0];
        var bitmap = Bitmap(3, depth, depth == 1 ? 0 : 2, Palette, raster, [0x40, 0, 0, 0]);
        var image = DesktopImage.DecodeIco(Icon(3, 1, depth, bitmap));

        Assert.Equal((3, 1), (image.Width, image.Height));
        Assert.Equal<byte>([40, 50, 60, 255, 10, 20, 30, 0, 40, 50, 60, 255], image.Rgba.ToArray());
    }

    /// <summary>Rejects palette indices outside the bitmap's declared color table.</summary>
    [Fact]
    public void RejectsPaletteIndexOutsideDeclaredTable()
    {
        var bitmap = Bitmap(1, 4, 2, Palette, [0x20, 0, 0, 0], [0, 0, 0, 0]);
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodeIco(Icon(1, 1, 4, bitmap)));
    }

    /// <summary>Expands ordinary uncompressed 16-bit BGR555 values and uses the transparency mask.</summary>
    [Fact]
    public void ExpandsBgr555Frames()
    {
        var bitmap = Bitmap(2, 16, 0, [], [0x00, 0x7C, 0xE0, 0x03], [0x40, 0, 0, 0]);
        var image = DesktopImage.DecodeIco(Icon(2, 1, 16, bitmap));
        Assert.Equal<byte>([255, 0, 0, 255, 0, 255, 0, 0], image.Rgba.ToArray());
    }

    /// <summary>Accepts an indexed PNG frame and preserves its embedded palette transparency.</summary>
    [Fact]
    public void ReadsIndexedPngFrames()
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAABAgMAAABmjvwnAAAACVBMVEUKFB4oMjxGUFoWrIR0AAAAAnRSTlMAgJsrThgAAAAKSURBVHicY5AAAAAaABktiPQ2AAAAAElFTkSuQmCC");
        var image = DesktopImage.DecodeIco(Icon(3, 1, 2, png));
        Assert.Equal<byte>([10, 20, 30, 0, 40, 50, 60, 128, 70, 80, 90, 255], image.Rgba.ToArray());
    }

    private static byte[] Bitmap(int width, int depth, int colorsUsed, byte[] palette, byte[] raster, byte[] mask)
    {
        byte[] bitmap = [.. new byte[40], .. palette, .. raster, .. mask];
        BinaryPrimitives.WriteInt32LittleEndian(bitmap, 40);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bitmap.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bitmap.AsSpan(14), (ushort)depth);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(32), colorsUsed);
        return bitmap;
    }

    private static byte[] Icon(int width, int height, int depth, byte[] payload)
    {
        byte[] icon = [0, 0, 1, 0, 1, 0, (byte)width, (byte)height, 0, 0, 1, 0, (byte)depth, 0, 0, 0, 0, 0, 22, 0, 0, 0,
            .. payload];
        BinaryPrimitives.WriteInt32LittleEndian(icon.AsSpan(14), payload.Length);
        return icon;
    }
}
