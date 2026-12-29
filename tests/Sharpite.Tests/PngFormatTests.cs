using System.Buffers.Binary;
using System.IO.Compression;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks PNG sample and pass reconstruction with explicit encoded fixtures.</summary>
public sealed class PngFormatTests
{
    /// <summary>Unpacks sub-byte samples with the leftmost sample in the most significant bits.</summary>
    [Theory]
    [InlineData(1, 0x58, "00FF00FFFF")]
    [InlineData(2, 0x1B, "0055AAFF55")]
    [InlineData(4, 0x0F, "00FF77")]
    [InlineData(8, 0x34, "3480")]
    public void ExpandsGrayscaleSamples(int depth, byte firstByte, string grayHex)
    {
        var gray = Convert.FromHexString(grayHex);
        var scanline = depth switch { 1 => new byte[] { 0, firstByte }, 2 => [0, firstByte, 0x40],
            4 => [0, firstByte, 0x70], _ => [0, firstByte, 0x80] };
        var image = DesktopImage.DecodePng(Png(gray.Length, 1, depth, 0, scanline));
        Assert.Equal<byte>(gray.SelectMany(value => new byte[] { value, value, value, 255 }), image.Rgba.ToArray());
    }

    /// <summary>Applies Sub to the encoded bytes before unpacking grayscale samples.</summary>
    [Fact]
    public void FiltersPackedRowsBeforeExpandingSamples()
    {
        var image = DesktopImage.DecodePng(Png(8, 1, 2, 0, [1, 0x1B, 0xC9]));
        byte[] gray = [0, 85, 170, 255, 255, 170, 85, 0];
        Assert.Equal<byte>(gray.SelectMany(value => new byte[] { value, value, value, 255 }), image.Rgba.ToArray());
    }

    /// <summary>Uses the palette alpha table and treats trailing entries as opaque.</summary>
    [Fact]
    public void ExpandsIndexedTransparency()
    {
        byte[] palette = [10, 20, 30, 40, 50, 60, 70, 80, 90];
        var png = Png(3, 1, 2, 3, [0, 0x18], ("PLTE", palette), ("tRNS", [0, 128]));
        Assert.Equal<byte>([10, 20, 30, 0, 40, 50, 60, 128, 70, 80, 90, 255],
            DesktopImage.DecodePng(png).Rgba.ToArray());
        Assert.Throws<InvalidDataException>(() => PngPixels.Decode(png, requireSquare: false));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(Png(1, 1, 2, 3, [0, 0xC0], ("PLTE", palette))));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(Png(1, 1, 2, 3, [0, 0])));
        Assert.Throws<InvalidDataException>(() =>
            DesktopImage.DecodePng(Png(1, 1, 2, 3, [0, 0], ("PLTE", palette), ("tRNS", [0, 1, 2, 3]))));
    }

    /// <summary>Compares full samples before rounding 16-bit grayscale and RGB.</summary>
    [Fact]
    public void ComparesTransparencyBeforeRescaling()
    {
        var gray = DesktopImage.DecodePng(Png(2, 1, 16, 0, [0, 1, 0, 1, 1], ("tRNS", [1, 0])));
        Assert.Equal<byte>([1, 1, 1, 0, 1, 1, 1, 255], gray.Rgba.ToArray());
        var rgb = DesktopImage.DecodePng(Png(2, 1, 16, 2, [0, 0, 128, 0, 129, 128, 128, 0, 127, 0, 129, 128, 128],
            ("tRNS", [0, 128, 0, 129, 128, 128])));
        Assert.Equal<byte>([0, 1, 128, 0, 0, 1, 128, 255], rgb.Rgba.ToArray());
        var packed = DesktopImage.DecodePng(Png(2, 1, 2, 0, [0, 0x60], ("tRNS", [0xFF, 0xFD])));
        Assert.Equal<byte>([85, 85, 85, 0, 170, 170, 170, 255], packed.Rgba.ToArray());
    }

    /// <summary>Preserves straight alpha when reducing 16-bit pixels.</summary>
    [Fact]
    public void Reduces16BitAlphaAndColor()
    {
        var grayAlpha = DesktopImage.DecodePng(Png(1, 1, 16, 4, [0, 128, 128, 0, 129]));
        Assert.Equal<byte>([128, 128, 128, 1], grayAlpha.Rgba.ToArray());
        var rgba = DesktopImage.DecodePng(Png(1, 1, 16, 6, [0, 255, 255, 0, 128, 0, 129, 128, 128]));
        Assert.Equal<byte>([255, 0, 1, 128], rgba.Rgba.ToArray());
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(Png(1, 1, 8, 6, [0, 1, 2, 3, 4], ("tRNS", [0]))));
    }

    /// <summary>Scatters all seven passes and resets each pass's filter history.</summary>
    [Fact]
    public void DecodesAdam7WithIndependentFilterHistory()
    {
        // A 5-by-5 image with grayscale sample y * 5 + x. Each group is one Adam7 pass.
        byte[] passes = [0, 0, 0, 4, 0, 20, 24, 2, 2, 2, 20, 0, 10, 12, 14,
            0, 1, 3, 0, 11, 13, 0, 21, 23, 0, 5, 6, 7, 8, 9, 0, 15, 16, 17, 18, 19];
        var png = BuildPng(5, 5, 8, 0, passes, [], interlaced: true);
        var image = DesktopImage.DecodePng(png);
        Assert.Equal((5, 5), (image.Width, image.Height));
        Assert.Equal<byte>(Enumerable.Range(0, 25).SelectMany(value => new byte[] { (byte)value, (byte)value, (byte)value, 255 }),
            image.Rgba.ToArray());
        Assert.Throws<EndOfStreamException>(() => DesktopImage.DecodePng(BuildPng(5, 5, 8, 0, passes[..^1], [], interlaced: true)));
        var narrow = DesktopImage.DecodePng(BuildPng(2, 1, 1, 3, [0, 0x80, 0, 0], [("PLTE", [0, 0, 0, 8, 9, 10])],
            interlaced: true));
        Assert.Equal<byte>([8, 9, 10, 255, 0, 0, 0, 255], narrow.Rgba.ToArray());
    }

    /// <summary>Requires consecutive image-data chunks for runtime decoding.</summary>
    [Fact]
    public void ChecksSplitDataAndMetadataOrder()
    {
        var fixtures = new (string Name, byte[] Payload)[] { ("PLTE", [4, 5, 6]), ("tRNS", [15]) };
        var split = BuildPng(1, 1, 8, 3, [0, 0], fixtures);
        Assert.Equal<byte>([4, 5, 6, 15], DesktopImage.DecodePng(split).Rgba.ToArray());
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(BuildPng(1, 1, 8, 3, [0, 0], fixtures, gap: true)));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(Png(1, 1, 8, 3, [0, 0], fixtures[1], fixtures[0])));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(Png(1, 1, 8, 3, [0, 0], fixtures[0], fixtures[1], fixtures[1])));
    }

    /// <summary>Recognizes validated IHDR bounds and sample depth without inflating the frame.</summary>
    [Fact]
    public void ReportsSupportedColorDepthFromValidatedHeader()
    {
        var png = BuildPng(2, 1, 16, 6, [], [], interlaced: true);
        Assert.Equal(64, PngPixels.GetSupportedColorDepth(png.AsSpan(0, 33)));
        Assert.Equal(0, PngPixels.GetSupportedColorDepth(png.AsSpan(0, 32)));
        Assert.Equal(0, PngPixels.GetSupportedColorDepth(Png(4097, 1, 8, 6, [])));
        Assert.Equal(0, PngPixels.GetSupportedColorDepth(Png(1, 1, 16, 3, [])));
        png[29] ^= 1;
        Assert.Equal(0, PngPixels.GetSupportedColorDepth(png));
    }

    private static byte[] Png(int width, int height, int depth, int color, byte[] scanlines,
        params (string Name, byte[] Payload)[] metadata) =>
        BuildPng(width, height, depth, color, scanlines, metadata);

    private static byte[] BuildPng(int width, int height, int depth, int color, byte[] scanlines,
        (string Name, byte[] Payload)[] metadata, bool interlaced = false, bool gap = false)
    {
        using var output = new MemoryStream();
        output.Write(PngPixels.Signature);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = (byte)depth;
        header[9] = (byte)color;
        header[12] = interlaced ? (byte)1 : (byte)0;
        Chunk(output, "IHDR", header);
        foreach (var (name, payload) in metadata) Chunk(output, name, payload);
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, true)) z.Write(scanlines);
        var bytes = compressed.ToArray();
        Chunk(output, "IDAT", bytes.AsSpan(0, 3));
        if (gap) Chunk(output, "tEXt", "key\0value"u8);
        Chunk(output, "IDAT", bytes.AsSpan(3));
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void Chunk(Stream output, string name, ReadOnlySpan<byte> payload)
    {
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(field, payload.Length);
        output.Write(field);
        var data = new byte[payload.Length + 4];
        System.Text.Encoding.ASCII.GetBytes(name, data);
        payload.CopyTo(data.AsSpan(4));
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(field, PngPixels.Crc(data));
        output.Write(field);
    }
}
