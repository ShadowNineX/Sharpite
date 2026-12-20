namespace Sharpite;

/// <summary>A desktop clipboard image in tightly packed, top-down RGBA8 with straight alpha.</summary>
public sealed class ClipboardImage
{
    internal const int HeaderSize = 8;
    internal const int MaxByteCount = 64 * 1024 * 1024 - HeaderSize;

    /// <summary>Creates an image by copying its pixels in row order from top to bottom.</summary>
    /// <param name="width">The positive width in pixels.</param>
    /// <param name="height">The positive height in pixels.</param>
    /// <param name="rgba">Exactly four bytes per pixel, in red, green, blue and alpha order.</param>
    public ClipboardImage(int width, int height, ReadOnlyMemory<byte> rgba)
        : this(width, height, CopyPixels(width, height, rgba)) { }

    private ClipboardImage(int width, int height, byte[] rgba)
    {
        Width = width;
        Height = height;
        Rgba = rgba;
    }

    /// <summary>The width in pixels.</summary>
    public int Width { get; }
    /// <summary>The height in pixels.</summary>
    public int Height { get; }
    /// <summary>The image pixels in RGBA order.</summary>
    public ReadOnlyMemory<byte> Rgba { get; }

    internal static int ByteCount(int width, int height)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0 || (long)width * height > MaxByteCount / 4)
            throw new ArgumentOutOfRangeException(nameof(height), "The clipboard image exceeds the pixel limit.");
        return width * height * 4;
    }

    internal static ClipboardImage FromOwned(int width, int height, byte[] rgba)
    {
        ValidateLength(width, height, rgba.Length);
        return new ClipboardImage(width, height, rgba);
    }

    private static byte[] CopyPixels(int width, int height, ReadOnlyMemory<byte> rgba)
    {
        ValidateLength(width, height, rgba.Length);
        return rgba.ToArray();
    }

    private static void ValidateLength(int width, int height, int length)
    {
        if (length != ByteCount(width, height))
            throw new ArgumentException("Clipboard images need exactly four bytes per pixel.", "rgba");
    }
}
