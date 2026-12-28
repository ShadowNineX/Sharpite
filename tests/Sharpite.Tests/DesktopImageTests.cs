extern alias SharpiteCli;

using System.Buffers.Binary;
using System.IO.Compression;
using Xunit;
using IconGenerator = SharpiteCli::Sharpite.Cli.IconGenerator;

namespace Sharpite.Tests;

/// <summary>Checks bounded decoding and CLI icon fitting with generated PNG fixtures.</summary>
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
