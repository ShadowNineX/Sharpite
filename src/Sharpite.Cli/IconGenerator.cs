using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Sharpite.Cli;

/// <summary>Creates desktop icon containers from a supported image.</summary>
internal static class IconGenerator
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    internal static int Generate(string input, string output, string name, string? fit, int[] pngSizes)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new ArgumentException("Icon name must contain only ASCII letters, digits, '.', '-' or '_'.");
        var sizes = pngSizes.Distinct().Order().ToArray();
        if (sizes.Length > 32 || sizes.Any(size => size is < 1 or > 1024))
            throw new ArgumentException("Request up to 32 distinct PNG sizes between 1 and 1024 pixels.");
        output = Path.GetFullPath(output);
        if (Directory.Exists(output) || File.Exists(output))
            throw new IOException("Icon output must be a new directory; choose a different --output.");
        var image = ReadPng(ReadSource(input, fit, allowManifest: true), fit);
        if (sizes.Length != 0)
        {
            Directory.CreateDirectory(output);
            foreach (var size in sizes)
                File.WriteAllBytes(Path.Combine(output, $"{size}x{size}.png"),
                    EncodePng(Resize(image.Pixels, image.Size, size), size));
            Console.WriteLine($"Generated PNG icons in {output}");
            return 0;
        }
        var layers = LinuxPackageFiles.IconSizes.ToDictionary(size => size, size => EncodePng(Resize(image.Pixels, image.Size, size), size));
        Directory.CreateDirectory(output);
        File.WriteAllBytes(Path.Combine(output, "icon.ico"), Ico(layers));
        File.WriteAllBytes(Path.Combine(output, "icon.icns"), Icns(layers));
        foreach (var size in LinuxPackageFiles.IconSizes)
        {
            var folder = Path.Combine(output, "hicolor", $"{size}x{size}", "apps");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name + ".png"), layers[size]);
        }
        Console.WriteLine($"Generated desktop icons in {output}");
        return 0;
    }

    private static byte[] ReadSource(string path, string? fit, bool allowManifest)
    {
        using var source = File.OpenRead(path);
        string extension = Path.GetExtension(path);
        bool manifest = allowManifest && extension.Equals(".json", StringComparison.OrdinalIgnoreCase);
        bool svg = extension.Equals(".svg", StringComparison.OrdinalIgnoreCase);
        if ((manifest || svg) && source.Length >= Signature.Length)
        {
            Span<byte> signature = stackalloc byte[Signature.Length];
            source.ReadExactly(signature);
            if (signature.SequenceEqual(Signature))
            {
                manifest = false;
                svg = false;
            }
            source.Position = 0;
        }

        if (svg)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("SVG icon generation requires Windows. Export an 8-bit RGBA PNG first.");
            return WindowsSvgIcon.Rasterize(source, fit);
        }

        if (!manifest)
        {
            if (source.Length > 96 * 1024 * 1024) throw new InvalidDataException("Icon source exceeds 96 MiB.");
            var bytes = new byte[(int)source.Length];
            source.ReadExactly(bytes);
            return bytes;
        }

        if (source.Length > 64 * 1024) throw new InvalidDataException("Icon manifest exceeds 64 KiB.");
        using var document = JsonDocument.Parse(source);
        string? defaultPath = document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("default", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(defaultPath))
            throw new InvalidDataException("Icon manifest requires a non-empty 'default' image path.");

        var manifestDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return ReadSource(Path.GetFullPath(defaultPath, manifestDirectory), fit, allowManifest: false);
    }

    private static (int Size, byte[] Pixels) ReadPng(byte[] bytes, string? fit)
    {
        if (bytes.Length < 8 || !bytes.AsSpan(0, 8).SequenceEqual(Signature)) throw new InvalidDataException("Input must be a PNG.");
        using var idat = new MemoryStream();
        int width = 0, height = 0, channels = 0, offset = 8;
        bool header = false, end = false, data = false;
        while (offset <= bytes.Length - 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
            if (length > int.MaxValue || length > bytes.Length - offset - 12) throw new InvalidDataException("Invalid PNG chunk length.");
            int count = (int)length;
            var type = bytes.AsSpan(offset + 4, 4);
            var content = bytes.AsSpan(offset + 8, count);
            if (Crc(bytes.AsSpan(offset + 4, count + 4)) != BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 8 + count, 4)))
                throw new InvalidDataException("PNG chunk checksum is invalid.");
            if (type.SequenceEqual("IHDR"u8))
            {
                if (header || offset != 8 || count != 13) throw new InvalidDataException("Invalid PNG header.");
                var w = BinaryPrimitives.ReadUInt32BigEndian(content);
                var h = BinaryPrimitives.ReadUInt32BigEndian(content[4..]);
                if (w is 0 or > 4096 || h is 0 or > 4096 || content[8] != 8 || content[9] is not (2 or 6) ||
                    content[10] != 0 || content[11] != 0 || content[12] != 0)
                    throw new InvalidDataException("Use a non-interlaced 8-bit RGB or RGBA PNG up to 4096 pixels per side.");
                if (w != h && fit is null)
                    throw new InvalidDataException("Use a square PNG or select --fit contain or --fit cover.");
                width = (int)w;
                height = (int)h;
                channels = content[9] == 6 ? 4 : 3;
                header = true;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (!header || end) throw new InvalidDataException("Invalid PNG data order.");
                idat.Write(content); data = true;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (!header || !data || count != 0) throw new InvalidDataException("Invalid PNG end.");
                end = true; offset += count + 12; break;
            }
            else if (type.SequenceEqual("tRNS"u8)) throw new InvalidDataException("PNG transparency chunks are not supported; use RGBA.");
            else if ((type[0] & 32) == 0) throw new InvalidDataException("Unsupported PNG critical chunk.");
            offset += count + 12;
        }
        if (!end || offset != bytes.Length) throw new InvalidDataException("Incomplete PNG.");
        int stride = checked(width * channels);
        var raw = new byte[checked((stride + 1) * height)];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        {
            z.ReadExactly(raw);
            if (z.ReadByte() != -1) throw new InvalidDataException("Unexpected PNG image data.");
        }
        // A square buffer lets the existing alpha-aware resampler treat a transparent
        // border and a centered crop just like a square source image.
        int size = fit == "cover" ? Math.Min(width, height) : Math.Max(width, height);
        int copyWidth = Math.Min(width, size);
        int copyHeight = Math.Min(height, size);
        int sourceX = (width - copyWidth) / 2;
        int sourceY = (height - copyHeight) / 2;
        int destinationX = (size - copyWidth) / 2;
        int destinationY = (size - copyHeight) / 2;
        var pixels = new byte[checked(size * size * 4)];
        var prior = new byte[stride];
        var row = new byte[stride];
        for (int y = 0; y < height; y++)
        {
            int start = y * (stride + 1); byte filter = raw[start];
            if (filter > 4) throw new InvalidDataException("Unsupported PNG filter.");
            for (int x = 0; x < stride; x++)
            {
                int a = x >= channels ? row[x - channels] : 0, b = prior[x], c = x >= channels ? prior[x - channels] : 0;
                int predictor = filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => Paeth(a, b, c) };
                row[x] = unchecked((byte)(raw[start + 1 + x] + predictor));
            }
            if (y >= sourceY && y < sourceY + copyHeight)
            {
                int target = ((destinationY + y - sourceY) * size + destinationX) * 4;
                int offsetInRow = sourceX * channels;
                if (channels == 4)
                    row.AsSpan(offsetInRow, copyWidth * 4).CopyTo(pixels.AsSpan(target));
                else
                {
                    for (int x = 0; x < copyWidth; x++)
                    {
                        row.AsSpan(offsetInRow + x * 3, 3).CopyTo(pixels.AsSpan(target + x * 4));
                        pixels[target + x * 4 + 3] = 255;
                    }
                }
            }
            (prior, row) = (row, prior);
        }
        return (size, pixels);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static byte[] Resize(byte[] source, int from, int to)
    {
        var result = new byte[to * to * 4];
        // Area averaging avoids losing detail when reducing a large icon and preserves alpha edges.
        for (int y = 0; y < to; y++) for (int x = 0; x < to; x++)
        {
            double left = (double)x * from / to, right = (double)(x + 1) * from / to;
            double top = (double)y * from / to, bottom = (double)(y + 1) * from / to;
            double alpha = 0, red = 0, green = 0, blue = 0, weight = 0;
            for (int sy = (int)top; sy < Math.Ceiling(bottom); sy++) for (int sx = (int)left; sx < Math.Ceiling(right); sx++)
            {
                double w = (Math.Min(right, sx + 1) - Math.Max(left, sx)) * (Math.Min(bottom, sy + 1) - Math.Max(top, sy));
                int i = (sy * from + sx) * 4; double a = source[i + 3] / 255.0;
                weight += w; alpha += w * a; red += w * a * source[i]; green += w * a * source[i + 1]; blue += w * a * source[i + 2];
            }
            int d = (y * to + x) * 4;
            if (alpha > 0) { result[d] = (byte)Math.Round(red / alpha); result[d + 1] = (byte)Math.Round(green / alpha); result[d + 2] = (byte)Math.Round(blue / alpha); }
            result[d + 3] = (byte)Math.Round(alpha / weight * 255);
        }
        return result;
    }

    private static byte[] EncodePng(byte[] pixels, int size)
    {
        using var result = new MemoryStream(); result.Write(Signature);
        var header = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(header, size); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), size);
        header[8] = 8; header[9] = 6; Chunk(result, "IHDR", header);
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, true))
            for (int y = 0; y < size; y++) { z.WriteByte(0); z.Write(pixels, y * size * 4, size * 4); }
        Chunk(result, "IDAT", compressed.ToArray()); Chunk(result, "IEND", []);
        return result.ToArray();
    }

    private static void Chunk(Stream output, string type, byte[] content)
    {
        Span<byte> value = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(value, content.Length); output.Write(value);
        var body = new byte[content.Length + 4]; Encoding.ASCII.GetBytes(type, body); content.CopyTo(body, 4); output.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(value, Crc(body)); output.Write(value);
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xffffffff;
        foreach (byte b in data) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xedb88320u & (uint)-(int)(crc & 1)); }
        return ~crc;
    }

    private static byte[] Ico(Dictionary<int, byte[]> layers)
    {
        int[] sizes = [16, 24, 32, 48, 64, 128, 256];
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)sizes.Length);
        int offset = 6 + sizes.Length * 16;
        foreach (int size in sizes)
        {
            writer.Write((byte)(size == 256 ? 0 : size)); writer.Write((byte)(size == 256 ? 0 : size));
            writer.Write((byte)0); writer.Write((byte)0); writer.Write((ushort)1); writer.Write((ushort)32);
            writer.Write(layers[size].Length); writer.Write(offset); offset += layers[size].Length;
        }
        foreach (int size in sizes) writer.Write(layers[size]);
        return stream.ToArray();
    }

    private static byte[] Icns(Dictionary<int, byte[]> layers)
    {
        (string Type, int Size)[] entries = [("icp4", 16), ("icp5", 32), ("icp6", 64), ("ic07", 128), ("ic08", 256), ("ic09", 512), ("ic10", 1024), ("ic11", 32), ("ic12", 64), ("ic13", 256), ("ic14", 512)];
        using var stream = new MemoryStream(); stream.Write("icns"u8);
        Span<byte> length = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(length, 8 + entries.Sum(e => 8 + layers[e.Size].Length)); stream.Write(length);
        foreach (var (type, size) in entries)
        {
            stream.Write(Encoding.ASCII.GetBytes(type)); BinaryPrimitives.WriteInt32BigEndian(length, layers[size].Length + 8); stream.Write(length); stream.Write(layers[size]);
        }
        return stream.ToArray();
    }
}
