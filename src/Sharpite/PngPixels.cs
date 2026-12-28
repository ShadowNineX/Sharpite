using System.Buffers.Binary;
using System.IO.Compression;

namespace Sharpite;

internal static class PngPixels
{
    internal static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];
    internal const int MaxDimension = 4096;
    internal const int MaxInputBytes = 96 * 1024 * 1024;

    internal static (int Width, int Height, byte[] Pixels) Decode(ReadOnlySpan<byte> bytes, bool requireSquare = false)
    {
        if (bytes.Length < 8 || !bytes[..8].SequenceEqual(Signature)) throw new InvalidDataException("Input must be a PNG.");
        if (bytes.Length > MaxInputBytes) throw new InvalidDataException("PNG source exceeds 96 MiB.");
        using var idat = new MemoryStream();
        int width = 0, height = 0, channels = 0, offset = 8;
        bool header = false, end = false, data = false;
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
                if (header || offset != 8 || count != 13) throw new InvalidDataException("Invalid PNG header.");
                var w = BinaryPrimitives.ReadUInt32BigEndian(content);
                var h = BinaryPrimitives.ReadUInt32BigEndian(content[4..]);
                if (w is 0 or > MaxDimension || h is 0 or > MaxDimension || content[8] != 8 || content[9] is not (2 or 6) ||
                    content[10] != 0 || content[11] != 0 || content[12] != 0)
                    throw new InvalidDataException("Use a non-interlaced 8-bit RGB or RGBA PNG up to 4096 pixels per side.");
                if (w != h && requireSquare)
                    throw new InvalidDataException("Use a square PNG or select --fit contain or --fit cover.");
                width = (int)w;
                height = (int)h;
                channels = content[9] == 6 ? 4 : 3;
                header = true;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (!header) throw new InvalidDataException("Invalid PNG data order.");
                idat.Write(content);
                data = true;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (!header || !data || count != 0) throw new InvalidDataException("Invalid PNG end.");
                end = true;
                offset += count + 12;
                break;
            }
            else if (type.SequenceEqual("tRNS"u8)) throw new InvalidDataException("PNG transparency chunks are not supported; use RGBA.");
            else if ((type[0] & 32) == 0) throw new InvalidDataException("Unsupported PNG critical chunk.");
            offset += count + 12;
        }
        if (!end || offset != bytes.Length) throw new InvalidDataException("Incomplete PNG.");

        int stride = width * channels;
        var pixels = new byte[width * height * 4];
        var prior = new byte[stride];
        var row = new byte[stride];
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        for (int y = 0; y < height; y++)
        {
            int filter = z.ReadByte();
            if (filter < 0) throw new EndOfStreamException();
            if (filter > 4) throw new InvalidDataException("Unsupported PNG filter.");
            z.ReadExactly(row);
            for (int x = 0; x < stride; x++)
            {
                int a = x >= channels ? row[x - channels] : 0;
                int b = prior[x];
                int c = x >= channels ? prior[x - channels] : 0;
                int predictor = filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => Paeth(a, b, c) };
                row[x] = unchecked((byte)(row[x] + predictor));
            }
            var destination = pixels.AsSpan(y * width * 4, width * 4);
            if (channels == 4) row.CopyTo(destination);
            else for (int x = 0; x < width; x++)
            {
                row.AsSpan(x * 3, 3).CopyTo(destination[(x * 4)..]);
                destination[x * 4 + 3] = 255;
            }
            (prior, row) = (row, prior);
        }
        if (z.ReadByte() != -1) throw new InvalidDataException("Unexpected PNG image data.");
        return (width, height, pixels);
    }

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
