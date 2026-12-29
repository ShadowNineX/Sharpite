using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Sharpite.Cli;

/// <summary>Creates desktop icon containers from a supported image.</summary>
internal static class IconGenerator
{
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

    internal static (int Width, int Height, byte[] Pixels) ReadArtwork(string path) =>
        PngPixels.Decode(ReadSource(path, "contain", allowManifest: false, preserveSvgAspect: true), requireSquare: false);

    internal static byte[] RenderContainedPng((int Width, int Height, byte[] Pixels) image, int width, int height)
    {
        var scale = Math.Min((double)width / image.Width, (double)height / image.Height);
        var scaledWidth = Math.Clamp((int)Math.Round(image.Width * scale), 1, width);
        var scaledHeight = Math.Clamp((int)Math.Round(image.Height * scale), 1, height);
        var scaled = Resize(image.Pixels, image.Width, image.Height, scaledWidth, scaledHeight);
        if (scaledWidth == width && scaledHeight == height) return EncodePng(scaled, width, height);

        var pixels = new byte[width * height * 4];
        var left = (width - scaledWidth) / 2;
        var top = (height - scaledHeight) / 2;
        for (int y = 0; y < scaledHeight; y++)
            scaled.AsSpan(y * scaledWidth * 4, scaledWidth * 4).CopyTo(pixels.AsSpan(((y + top) * width + left) * 4));
        return EncodePng(pixels, width, height);
    }

    private static byte[] ReadSource(string path, string? fit, bool allowManifest, bool preserveSvgAspect = false)
    {
        using var source = File.OpenRead(path);
        string extension = Path.GetExtension(path);
        bool manifest = allowManifest && extension.Equals(".json", StringComparison.OrdinalIgnoreCase);
        bool svg = extension.Equals(".svg", StringComparison.OrdinalIgnoreCase);
        if ((manifest || svg) && source.Length >= PngPixels.Signature.Length)
        {
            Span<byte> signature = stackalloc byte[PngPixels.Signature.Length];
            source.ReadExactly(signature);
            if (signature.SequenceEqual(PngPixels.Signature))
            {
                manifest = false;
                svg = false;
            }
            source.Position = 0;
        }

        if (svg) return SvgIconRasterizer.Rasterize(source, fit, preserveSvgAspect);

        if (!manifest)
        {
            if (source.Length > PngPixels.MaxInputBytes) throw new InvalidDataException("Icon source exceeds 96 MiB.");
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
        var (width, height, source) = PngPixels.Decode(bytes, requireSquare: fit is null);
        if (width == height) return (width, source);
        // Fit the rectangular source before the existing alpha-aware resampler runs.
        int size = fit == "cover" ? Math.Min(width, height) : Math.Max(width, height);
        int copyWidth = Math.Min(width, size);
        int copyHeight = Math.Min(height, size);
        int sourceX = (width - copyWidth) / 2;
        int sourceY = (height - copyHeight) / 2;
        int destinationX = (size - copyWidth) / 2;
        int destinationY = (size - copyHeight) / 2;
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < copyHeight; y++)
            source.AsSpan(((sourceY + y) * width + sourceX) * 4, copyWidth * 4)
                .CopyTo(pixels.AsSpan(((destinationY + y) * size + destinationX) * 4));
        return (size, pixels);
    }

    private static byte[] Resize(byte[] source, int from, int to) => Resize(source, from, from, to, to);

    private static byte[] Resize(byte[] source, int fromWidth, int fromHeight, int width, int height)
    {
        var result = new byte[width * height * 4];
        // Area averaging avoids losing detail when reducing a large icon and preserves alpha edges.
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            double left = (double)x * fromWidth / width, right = (double)(x + 1) * fromWidth / width;
            double top = (double)y * fromHeight / height, bottom = (double)(y + 1) * fromHeight / height;
            double alpha = 0, red = 0, green = 0, blue = 0, weight = 0;
            for (int sy = (int)top; sy < Math.Ceiling(bottom); sy++) for (int sx = (int)left; sx < Math.Ceiling(right); sx++)
            {
                double w = (Math.Min(right, sx + 1) - Math.Max(left, sx)) * (Math.Min(bottom, sy + 1) - Math.Max(top, sy));
                int i = (sy * fromWidth + sx) * 4; double a = source[i + 3] / 255.0;
                weight += w; alpha += w * a; red += w * a * source[i]; green += w * a * source[i + 1]; blue += w * a * source[i + 2];
            }
            int d = (y * width + x) * 4;
            if (alpha > 0) { result[d] = (byte)Math.Round(red / alpha); result[d + 1] = (byte)Math.Round(green / alpha); result[d + 2] = (byte)Math.Round(blue / alpha); }
            result[d + 3] = (byte)Math.Round(alpha / weight * 255);
        }
        return result;
    }

    private static byte[] EncodePng(byte[] pixels, int size) => EncodePng(pixels, size, size);

    private static byte[] EncodePng(byte[] pixels, int width, int height)
    {
        using var result = new MemoryStream(); result.Write(PngPixels.Signature);
        var header = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(header, width); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; header[9] = 6; Chunk(result, "IHDR", header);
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, true))
            for (int y = 0; y < height; y++) { z.WriteByte(0); z.Write(pixels, y * width * 4, width * 4); }
        Chunk(result, "IDAT", compressed.ToArray()); Chunk(result, "IEND", []);
        return result.ToArray();
    }

    private static void Chunk(Stream output, string type, byte[] content)
    {
        Span<byte> value = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(value, content.Length); output.Write(value);
        var body = new byte[content.Length + 4]; Encoding.ASCII.GetBytes(type, body); content.CopyTo(body, 4); output.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(value, PngPixels.Crc(body)); output.Write(value);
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
