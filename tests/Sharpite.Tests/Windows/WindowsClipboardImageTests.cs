using System.Buffers.Binary;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks Windows clipboard bitmap conversion without changing the system clipboard.</summary>
public sealed class WindowsClipboardImageTests
{
    /// <summary>A top-down V5 bitmap advertises its channel masks and preserves every RGBA byte.</summary>
    [Fact]
    public void DibV5RoundTripsTopDownRgba()
    {
        byte[] rgba = [11, 22, 33, 44, 80, 90, 100, 0, 120, 130, 140, 180, 200, 201, 202, 255];
        var packed = WindowsClipboardDib.Encode(new ClipboardImage(2, 2, rgba));

        Assert.Equal(124, BinaryPrimitives.ReadInt32LittleEndian(packed));
        Assert.Equal(-2, BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(8)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(16)));
        Assert.Equal(0x00ff0000u, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(40)));
        Assert.Equal(0xff000000u, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(52)));
        Assert.Equal(new byte[] { 33, 22, 11, 44 }, packed[124..128]);
        var decoded = Assert.IsType<ClipboardImage>(WindowsClipboardDib.Decode(packed));
        Assert.Equal(2, decoded.Width);
        Assert.Equal(2, decoded.Height);
        Assert.Equal(rgba, decoded.Rgba.ToArray());
    }

    /// <summary>A classic 24-bit clipboard bitmap has bottom-up BGR rows with DWORD padding.</summary>
    [Fact]
    public void ClassicDibIgnoresRowPaddingAndFlipsBottomUpRows()
    {
        var packed = Header(width: 2, signedHeight: 2, bits: 24, size: 56);
        byte[] pixels = [0, 0, 255, 0, 255, 0, 123, 123, 255, 0, 0, 255, 255, 255, 123, 123];
        pixels.CopyTo(packed, 40);

        var decoded = Assert.IsType<ClipboardImage>(WindowsClipboardDib.Decode(packed));
        byte[] expected = [0, 0, 255, 255, 255, 255, 255, 255, 255, 0, 0, 255, 0, 255, 0, 255];
        Assert.Equal(expected, decoded.Rgba.ToArray());
        Assert.Null(WindowsClipboardDib.Decode(packed.AsSpan(0, packed.Length - 1)));
    }

    /// <summary>An ordinary 32-bit BI_RGB bitmap does not use its high byte for alpha.</summary>
    [Fact]
    public void RgbDibTreatsUnusedHighByteAsOpaque()
    {
        var packed = Header(width: 1, signedHeight: -1, bits: 32, size: 44);
        byte[] pixels = [56, 34, 12, 0];
        pixels.CopyTo(packed, 40);

        var decoded = Assert.IsType<ClipboardImage>(WindowsClipboardDib.Decode(packed));
        Assert.Equal(new byte[] { 12, 34, 56, 255 }, decoded.Rgba.ToArray());
    }

    /// <summary>A classic 16-bit bitmap uses mask values immediately after its information header.</summary>
    [Fact]
    public void BitfieldsDibUsesValidatedMasks()
    {
        var packed = Header(width: 2, signedHeight: -1, bits: 16, size: 56);
        BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(16), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(40), 0xf800);
        BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(44), 0x07e0);
        BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(48), 0x001f);
        BinaryPrimitives.WriteUInt16LittleEndian(packed.AsSpan(52), 0xf800);
        BinaryPrimitives.WriteUInt16LittleEndian(packed.AsSpan(54), 0x003f);

        var decoded = Assert.IsType<ClipboardImage>(WindowsClipboardDib.Decode(packed));
        byte[] expected = [255, 0, 0, 255, 0, 4, 255, 255];
        Assert.Equal(expected, decoded.Rgba.ToArray());

        BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(44), 0xffe0);
        Assert.Null(WindowsClipboardDib.Decode(packed));
    }

    /// <summary>A declared palette defines the available indexes in an indexed clipboard bitmap.</summary>
    [Fact]
    public void IndexedDibRejectsIndexesOutsideItsPalette()
    {
        var packed = Header(width: 2, signedHeight: 1, bits: 4, size: 52);
        BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(32), 2);
        byte[] palette = [0, 0, 0, 0, 255, 255, 255, 0];
        palette.CopyTo(packed, 40);
        packed[48] = 0x10;

        var decoded = Assert.IsType<ClipboardImage>(WindowsClipboardDib.Decode(packed));
        byte[] expected = [255, 255, 255, 255, 0, 0, 0, 255];
        Assert.Equal(expected, decoded.Rgba.ToArray());

        packed[48] = 0x20;
        Assert.Null(WindowsClipboardDib.Decode(packed));
    }

    /// <summary>A registered PNG uses the built-in Windows codec and preserves straight alpha.</summary>
    [Fact]
    public void PngDecodesToStraightRgba()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000)) return;
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAAGklEQVR4nGPgFlPUCYhKYWCoaOrZcuLkqf8AKUAHEUR1i9kAAAAASUVORK5CYII=");
        var result = Assert.IsType<ClipboardImage>(WindowsClipboardPng.Decode(png));
        Assert.Equal(2, result.Width);
        Assert.Equal(2, result.Height);
        byte[] expected = [11, 22, 33, 44, 80, 90, 100, 0, 120, 130, 140, 180, 200, 201, 202, 255];
        Assert.Equal(expected, result.Rgba.ToArray());

        Assert.Null(WindowsClipboardPng.Decode(png.AsSpan(0, 20)));
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), uint.MaxValue);
        Assert.Null(WindowsClipboardPng.Decode(png));
    }

    private static byte[] Header(int width, int signedHeight, ushort bits, int size)
    {
        var bytes = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), signedHeight);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14), bits);
        return bytes;
    }
}
