extern alias SharpiteCli;

using System.Buffers.Binary;
using System.IO.Compression;
using Xunit;
using IconGenerator = SharpiteCli::Sharpite.Cli.IconGenerator;

namespace Sharpite.Tests;

/// <summary>Checks bounded decoding and CLI icon fitting with generated PNG and ICO fixtures.</summary>
public sealed class DesktopImageTests
{
    /// <summary>Preserves rectangular row order and alpha, including RGB values under zero alpha.</summary>
    [Fact]
    public void RgbaDecodesExactlyAndRawConstructionCopies()
    {
        byte[] first = [8, 24, 70, 0, 100, 145, 232, 128];
        byte[] second = [9, 25, 71, 3, 104, 151, 240, 255];
        var image = DesktopImage.DecodePng(Png(2, 2, true,
            [0, .. first, 2, .. second.Zip(first, (value, up) => (byte)(value - up))]));
        Assert.Equal((2, 2), (image.Width, image.Height));
        Assert.Equal<byte>([.. first, .. second], image.Rgba.ToArray());

        var copied = new DesktopImage(2, 1, first);
        first[0] = 0;
        Assert.Equal(8, copied.Rgba.Span[0]);
        Assert.Throws<ArgumentException>(() => new DesktopImage(3, 1, first));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DesktopImage(int.MaxValue, 1, []));
    }

    /// <summary>Expands RGB to opaque RGBA and rejects corrupt, oversized and overlong image data.</summary>
    [Fact]
    public void RgbExpandsAndMalformedPngsAreRejected()
    {
        var png = Png(2, 1, false, [1, 8, 24, 70, 1, 1, 1]);
        var image = DesktopImage.DecodePng(png);
        Assert.Equal((2, 1), (image.Width, image.Height));
        Assert.Equal<byte>([8, 24, 70, 255, 9, 25, 71, 255], image.Rgba.ToArray());
        png[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(png));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(Png(4097, 1, false, [0])));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(Png(1, 1, false, [0, 1, 2, 3, 4])));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodePng(Png(1, 1, false, [0, 1, 2, 3])[..^12]));
    }

    /// <summary>Reconstructs the filters that use both the previous row and the current pixel's left neighbor.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void ReconstructsAverageAndPaethRows(int filter)
    {
        byte[] firstRow = [10, 20, 30, 40, 50, 60, 70, 80];
        byte[] encoded = filter == 3 ? [9, 12, 17, 24, 23, 23, 25, 26] : [4, 2, 2, 4, 5, 4, 6, 8];
        var image = DesktopImage.DecodePng(Png(2, 2, true, [0, .. firstRow, (byte)filter, .. encoded]));
        Assert.Equal<byte>([.. firstRow, 14, 22, 32, 44, 55, 64, 76, 88], image.Rgba.ToArray());
    }

    /// <summary>Exercises the normal CLI path with known crop and padding output.</summary>
    [Fact]
    public void IconGenerationPreservesContainCoverAndSquareRequirement()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-image-fixture-");
        try
        {
            byte[] row = [0, 5, 6, 7, 50, 60, 70, 90, 100, 110, 125, 135];
            var input = Path.Combine(directory.FullName, "rect.png");
            File.WriteAllBytes(input, Png(4, 2, false, [0, .. row, 0, .. row]));
            string Output(string name) => Path.Combine(directory.FullName, name);
            Assert.Throws<InvalidDataException>(() => IconGenerator.Generate(input, Output("no-fit"), "fixture", null, [4]));

            Assert.Equal(0, IconGenerator.Generate(input, Output("contain"), "fixture", "contain", [4]));
            var contain = DesktopImage.DecodePng(File.ReadAllBytes(Path.Combine(Output("contain"), "4x4.png")));
            Assert.Equal<byte>(new byte[16], contain.Rgba.Span[..16].ToArray());
            Assert.Equal<byte>([0, 5, 6, 255, 7, 50, 60, 255, 70, 90, 100, 255, 110, 125, 135, 255],
                contain.Rgba.Span.Slice(16, 16).ToArray());
            Assert.Equal<byte>(new byte[16], contain.Rgba.Span[^16..].ToArray());

            Assert.Equal(0, IconGenerator.Generate(input, Output("cover"), "fixture", "cover", [2]));
            var cover = DesktopImage.DecodePng(File.ReadAllBytes(Path.Combine(Output("cover"), "2x2.png")));
            Assert.Equal<byte>([7, 50, 60, 255, 70, 90, 100, 255, 7, 50, 60, 255, 70, 90, 100, 255], cover.Rgba.ToArray());
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Ranks depth before area and keeps directory order for equal frames.</summary>
    [Fact]
    public void IcoPrefersColorDepthThenAreaAndFirstTie()
    {
        var opaque = Png(3, 1, false, [0, 5, 6, 7, 8, 9, 10, 11, 12, 13]);
        var smaller = Png(1, 1, true, [0, 9, 8, 7, 6]);
        var chosen = Png(2, 1, true, [0, 12, 34, 56, 128, 9, 10, 11, 0]);
        var later = Png(2, 1, true, [0, 0, 0, 0, 0, 0, 0, 0, 0]);
        var result = DesktopImage.Decode(Ico((3, 1, opaque), (1, 1, smaller), (2, 1, chosen), (2, 1, later)));
        Assert.Equal((2, 1), (result.Width, result.Height));
        Assert.Equal<byte>([12, 34, 56, 128, 9, 10, 11, 0], result.Rgba.ToArray());
        Assert.Equal<byte>([9, 8, 7, 6], DesktopImage.Decode(smaller).Rgba.ToArray());
        Assert.Throws<InvalidDataException>(() => DesktopImage.Decode([1, 2, 3]));
    }

    /// <summary>Restores bottom-up BGR colors and the separately padded one-bit mask.</summary>
    [Fact]
    public void IcoDecodesPadded24BitBitmapAndMask()
    {
        var dib = Bitmap(2, 2, 24,
            [90, 80, 70, 120, 110, 100, 99, 99, 30, 20, 10, 60, 50, 40, 99, 99],
            [0x40, 0, 0, 0, 0x80, 0, 0, 0]);
        var image = DesktopImage.DecodeIco(Ico((2, 2, dib)));
        Assert.Equal((2, 2), (image.Width, image.Height));
        Assert.Equal<byte>([10, 20, 30, 0, 40, 50, 60, 255, 70, 80, 90, 255, 100, 110, 120, 0], image.Rgba.ToArray());
    }

    /// <summary>Uses meaningful bitmap alpha and falls back to the mask for an entirely zero alpha plane.</summary>
    [Fact]
    public void IcoHandlesBoth32BitTransparencyConventions()
    {
        byte[] bitmapBytes = [30, 20, 10, 128, 60, 50, 40, 0];
        byte[] mask = [0x80, 0, 0, 0];
        var argb = DesktopImage.DecodeIco(Ico((2, 1, Bitmap(2, 1, 32, bitmapBytes, mask))));
        Assert.Equal<byte>([10, 20, 30, 128, 40, 50, 60, 0], argb.Rgba.ToArray());

        bitmapBytes[3] = 0;
        var xrgb = DesktopImage.DecodeIco(Ico((2, 1, Bitmap(2, 1, 32, bitmapBytes, mask))));
        Assert.Equal<byte>([10, 20, 30, 0, 40, 50, 60, 255], xrgb.Rgba.ToArray());
    }

    /// <summary>Checks ICO dimension sentinels, truncated ranges and inconsistent frame dimensions.</summary>
    [Fact]
    public void IcoValidatesFrameRangesAndDimensions()
    {
        var bitmap = Bitmap(1, 1, 32, [30, 20, 10, 255], [0, 0, 0, 0]);
        var ico = Ico((1, 1, bitmap));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodeIco(ico[..^1]));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodeIco(Ico((1, 1, bitmap[..^1]))));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodeIco(Ico((2, 1, bitmap))));
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodeIco(Ico((2, 1, Png(1, 1, true, [0, 0, 0, 0, 0])))));
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(18), 6);
        Assert.Throws<InvalidDataException>(() => DesktopImage.DecodeIco(ico));

        var wide = DesktopImage.DecodeIco(Ico((256, 1, Png(256, 1, true, new byte[1 + 256 * 4]))));
        Assert.Equal((256, 1, 1024), (wide.Width, wide.Height, wide.Rgba.Length));
    }

    private static byte[] Ico(params (int Width, int Height, byte[] Bytes)[] frames)
    {
        int offset = 6 + frames.Length * 16;
        var ico = new byte[offset + frames.Sum(frame => frame.Bytes.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4), (ushort)frames.Length);
        for (int i = 0; i < frames.Length; i++)
        {
            var (width, height, bytes) = frames[i];
            var entry = ico.AsSpan(6 + i * 16, 16);
            entry[0] = unchecked((byte)width);
            entry[1] = unchecked((byte)height);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], bytes.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], offset);
            bytes.CopyTo(ico, offset);
            offset += bytes.Length;
        }
        return ico;
    }

    private static byte[] Bitmap(int width, int height, ushort depth, byte[] colors, byte[] mask)
    {
        var bitmap = new byte[40 + colors.Length + mask.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bitmap, 40);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(8), height * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bitmap.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bitmap.AsSpan(14), depth);
        colors.CopyTo(bitmap, 40);
        mask.CopyTo(bitmap, 40 + colors.Length);
        return bitmap;
    }

    private static byte[] Png(int width, int height, bool alpha, byte[] scanlines)
    {
        using var png = new MemoryStream();
        png.Write(PngPixels.Signature);
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = alpha ? (byte)6 : (byte)2;
        WriteChunk(png, "IHDR"u8, header);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(scanlines);
        WriteChunk(png, "IDAT"u8, compressed.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream png, ReadOnlySpan<byte> name, ReadOnlySpan<byte> content)
    {
        var data = new byte[4 + content.Length];
        name.CopyTo(data);
        content.CopyTo(data.AsSpan(4));
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(field, content.Length);
        png.Write(field);
        png.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(field, PngPixels.Crc(data));
        png.Write(field);
    }
}
