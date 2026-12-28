namespace Sharpite;

/// <summary>A desktop image in tightly packed, top-down RGBA8 with straight alpha.</summary>
public sealed class DesktopImage
{
    /// <summary>Creates an image by copying its pixels.</summary>
    /// <param name="width">Image width from 1 to 4096 pixels.</param>
    /// <param name="height">Image height from 1 to 4096 pixels.</param>
    /// <param name="rgba">Exactly four bytes per pixel in red, green, blue and alpha order.</param>
    public DesktopImage(int width, int height, ReadOnlySpan<byte> rgba)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, PngPixels.MaxDimension);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, PngPixels.MaxDimension);
        if (rgba.Length != width * height * 4)
            throw new ArgumentException("Desktop images need exactly four bytes per pixel.", nameof(rgba));
        Width = width;
        Height = height;
        Rgba = rgba.ToArray();
    }

    private DesktopImage(int width, int height, byte[] pixels) => (Width, Height, Rgba) = (width, height, pixels);

    /// <summary>The width in pixels.</summary>
    public int Width { get; }

    /// <summary>The height in pixels.</summary>
    public int Height { get; }

    /// <summary>The image pixels in RGBA order.</summary>
    public ReadOnlyMemory<byte> Rgba { get; }

    /// <summary>Decodes a non-interlaced 8-bit RGB or RGBA PNG supplied as bytes.</summary>
    /// <param name="png">A PNG up to 96 MiB and 4096 pixels per side.</param>
    /// <returns>The decoded pixels, with alpha set to 255 for RGB input.</returns>
    public static DesktopImage DecodePng(ReadOnlySpan<byte> png)
    {
        var (width, height, pixels) = PngPixels.Decode(png);
        return new DesktopImage(width, height, pixels);
    }
}
