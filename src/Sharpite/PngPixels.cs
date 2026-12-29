using System.Buffers.Binary;
using System.IO.Compression;

namespace Sharpite;

internal static class PngPixels
{
    internal static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];
    internal const int MaxDimension = 4096;
    internal const int MaxInputBytes = 96 * 1024 * 1024;

    private readonly record struct Format(int Width, int Height, int Depth, int Color, int Channels, bool Interlaced);
    private readonly record struct Pass(int X, int Y, int StepX, int StepY);

    private static readonly Pass[] Adam7 =
        [new(0, 0, 8, 8), new(4, 0, 8, 8), new(0, 4, 4, 8), new(2, 0, 4, 4),
         new(0, 2, 2, 4), new(1, 0, 2, 2), new(0, 1, 1, 2)];

    internal static (int Width, int Height, byte[] Pixels) Decode(ReadOnlySpan<byte> bytes) =>
        Decode(bytes, iconProfile: false, requireSquare: false);

    // The CLI passes its fit policy explicitly and keeps its original source format limits.
    internal static (int Width, int Height, byte[] Pixels) Decode(ReadOnlySpan<byte> bytes, bool requireSquare) =>
        Decode(bytes, iconProfile: true, requireSquare);

    internal static int GetSupportedColorDepth(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 33 or > MaxInputBytes || !bytes.StartsWith(Signature) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13 || !bytes[12..16].SequenceEqual("IHDR"u8) ||
            Crc(bytes[12..29]) != BinaryPrimitives.ReadUInt32BigEndian(bytes[29..]))
            return 0;
        return TryReadFormat(bytes[16..29], iconProfile: false, out var format) ? format.Channels * format.Depth : 0;
    }

    private static (int Width, int Height, byte[] Pixels) Decode(ReadOnlySpan<byte> bytes, bool iconProfile, bool requireSquare)
    {
        if (bytes.Length < 8 || !bytes[..8].SequenceEqual(Signature)) throw new InvalidDataException("Input must be a PNG.");
        if (bytes.Length > MaxInputBytes) throw new InvalidDataException("PNG source exceeds 96 MiB.");
        using var idat = new MemoryStream();
        int offset = 8;
        Format format = default;
        byte[]? palette = null, transparency = null;
        bool end = false, data = false, dataEnded = false;
        while (offset <= bytes.Length - 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (length > bytes.Length - offset - 12) throw new InvalidDataException("Invalid PNG chunk length.");
            int count = (int)length;
            var type = bytes.Slice(offset + 4, 4);
            var content = bytes.Slice(offset + 8, count);
            if (Crc(bytes.Slice(offset + 4, count + 4)) != BinaryPrimitives.ReadUInt32BigEndian(bytes[(offset + 8 + count)..]))
                throw new InvalidDataException("PNG chunk checksum is invalid.");
            if (type.SequenceEqual("IHDR"u8))
            {
                if (offset != 8 || count != 13) throw new InvalidDataException("Invalid PNG header.");
                format = ReadFormat(content, iconProfile, requireSquare);
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (format.Width == 0 || (!iconProfile && (dataEnded || (format.Color == 3 && palette is null))))
                    throw new InvalidDataException("Invalid PNG data order.");
                idat.Write(content);
                data = true;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (!data || count != 0) throw new InvalidDataException("Invalid PNG end.");
                end = true;
                offset += count + 12;
                break;
            }
            else if (!iconProfile && type.SequenceEqual("PLTE"u8))
            {
                if (format.Color is not (2 or 3 or 6) || data || palette is not null || transparency is not null ||
                    count is < 3 or > 768 || count % 3 != 0 || (format.Color == 3 && count / 3 > (1 << format.Depth)))
                    throw new InvalidDataException("Invalid PNG palette.");
                palette = content.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                if (iconProfile) throw new InvalidDataException("PNG transparency chunks are not supported; use RGBA.");
                bool valid = format.Channels != 0 && (format.Color switch
                {
                    0 => count == 2,
                    2 => count == 6,
                    3 => palette is not null && count <= palette.Length / 3,
                    _ => false,
                });
                if (data || transparency is not null || !valid) throw new InvalidDataException("Invalid PNG transparency.");
                transparency = content.ToArray();
            }
            else if ((type[0] & 32) == 0) throw new InvalidDataException("Unsupported PNG critical chunk.");
            else if (data) dataEnded = true;
            offset += count + 12;
        }
        if (!end || offset != bytes.Length) throw new InvalidDataException("Incomplete PNG.");

        var pixels = new byte[format.Width * format.Height * 4];
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        if (format.Interlaced)
        {
            foreach (var pass in Adam7) DecodePass(z, format, pass, palette, transparency, pixels);
        }
        else DecodePass(z, format, new(0, 0, 1, 1), palette, transparency, pixels);
        if (z.ReadByte() != -1) throw new InvalidDataException("Unexpected PNG image data.");
        return (format.Width, format.Height, pixels);
    }

    private static Format ReadFormat(ReadOnlySpan<byte> header, bool iconProfile, bool requireSquare)
    {
        if (!TryReadFormat(header, iconProfile, out var format))
            throw new InvalidDataException(iconProfile
                ? "Use a non-interlaced 8-bit RGB or RGBA PNG up to 4096 pixels per side."
                : "Invalid PNG dimensions, color format or encoding.");
        if (format.Width != format.Height && requireSquare)
            throw new InvalidDataException("Use a square PNG or select --fit contain or --fit cover.");
        return format;
    }

    private static bool TryReadFormat(ReadOnlySpan<byte> header, bool iconProfile, out Format format)
    {
        var width = BinaryPrimitives.ReadUInt32BigEndian(header);
        var height = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        int depth = header[8];
        int color = header[9];
        int channels = color switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        bool validDepth = color switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            2 or 4 or 6 => depth is 8 or 16,
            _ => false,
        };
        if (width is 0 or > MaxDimension || height is 0 or > MaxDimension || !validDepth ||
            header[10] != 0 || header[11] != 0 || header[12] > 1 ||
            (iconProfile && (depth != 8 || color is not (2 or 6) || header[12] != 0)))
        {
            format = default;
            return false;
        }
        format = new((int)width, (int)height, depth, color, channels, header[12] == 1);
        return true;
    }

    private static void DecodePass(ZLibStream z, Format format, Pass pass, byte[]? palette, byte[]? transparency, byte[] pixels)
    {
        if (pass.X >= format.Width || pass.Y >= format.Height) return;
        int width = (format.Width - 1 - pass.X) / pass.StepX + 1;
        int bitsPerPixel = format.Channels * format.Depth;
        int stride = (width * bitsPerPixel + 7) / 8;
        int filterBytes = (bitsPerPixel + 7) / 8;
        var prior = new byte[stride];
        var row = new byte[stride];
        for (int y = pass.Y; y < format.Height; y += pass.StepY)
        {
            int filter = z.ReadByte();
            if (filter < 0) throw new EndOfStreamException();
            if (filter > 4) throw new InvalidDataException("Unsupported PNG filter.");
            z.ReadExactly(row);
            for (int x = 0; x < stride; x++)
            {
                int a = x >= filterBytes ? row[x - filterBytes] : 0;
                int b = prior[x];
                int c = x >= filterBytes ? prior[x - filterBytes] : 0;
                int predictor = filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => Paeth(a, b, c) };
                row[x] = unchecked((byte)(row[x] + predictor));
            }
            if (format.Color == 6 && format.Depth == 8 && pass.StepX == 1)
                row.CopyTo(pixels.AsSpan((y * format.Width + pass.X) * 4));
            else
            {
                for (int x = 0; x < width; x++)
                    WritePixel(row, x * format.Channels, format, palette, transparency,
                        pixels.AsSpan((y * format.Width + pass.X + x * pass.StepX) * 4, 4));
            }
            (prior, row) = (row, prior);
        }
    }

    private static void WritePixel(ReadOnlySpan<byte> row, int sample, Format format, byte[]? palette,
        byte[]? transparency, Span<byte> pixel)
    {
        int depth = format.Depth;
        int first = ReadSample(row, sample, depth);
        if (format.Color == 3)
        {
            int entry = first * 3;
            if (palette is null || entry >= palette.Length) throw new InvalidDataException("Invalid PNG palette index.");
            palette.AsSpan(entry, 3).CopyTo(pixel);
            pixel[3] = transparency is not null && first < transparency.Length ? transparency[first] : (byte)255;
            return;
        }
        pixel[0] = Scale(first, depth);
        pixel[3] = 255;
        if (format.Color is 0 or 4)
        {
            pixel[1] = pixel[2] = pixel[0];
            if (format.Color == 4) pixel[3] = Scale(ReadSample(row, sample + 1, depth), depth);
            else if (transparency is not null && first == TransparencySample(transparency, depth)) pixel[3] = 0;
            return;
        }
        int green = ReadSample(row, sample + 1, depth);
        int blue = ReadSample(row, sample + 2, depth);
        pixel[1] = Scale(green, depth);
        pixel[2] = Scale(blue, depth);
        if (format.Color == 6) pixel[3] = Scale(ReadSample(row, sample + 3, depth), depth);
        else if (transparency is not null && first == TransparencySample(transparency, depth) &&
            green == TransparencySample(transparency.AsSpan(2), depth) &&
            blue == TransparencySample(transparency.AsSpan(4), depth)) pixel[3] = 0;
    }

    private static int ReadSample(ReadOnlySpan<byte> row, int sample, int depth)
    {
        if (depth == 8) return row[sample];
        if (depth == 16) return BinaryPrimitives.ReadUInt16BigEndian(row[(sample * 2)..]);
        int bit = sample * depth;
        return (row[bit / 8] >> (8 - depth - (bit % 8))) & ((1 << depth) - 1);
    }

    private static int TransparencySample(ReadOnlySpan<byte> data, int depth) =>
        BinaryPrimitives.ReadUInt16BigEndian(data) & ((1 << depth) - 1);

    private static byte Scale(int sample, int depth) => (byte)(depth switch
    {
        8 => sample,
        16 => (sample + 128) / 257,
        _ => sample * 255 / ((1 << depth) - 1),
    });

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    internal static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xffffffff;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xedb88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }
}
