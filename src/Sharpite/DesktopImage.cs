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

    /// <summary>Detects and decodes a supported PNG or ICO image supplied as bytes.</summary>
    /// <param name="bytes">The encoded image, within the format's size limit.</param>
    /// <returns>The decoded pixels.</returns>
    /// <exception cref="InvalidDataException">The image format is unknown.</exception>
    public static DesktopImage Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(PngPixels.Signature)) return DecodePng(bytes);
        if (bytes.StartsWith(IcoPixels.Signature)) return DecodeIco(bytes);
        throw new InvalidDataException("Input must be a supported PNG or ICO image.");
    }

    /// <summary>Decodes a PNG supplied as bytes, including indexed, grayscale, 16-bit and Adam7 images.</summary>
    /// <param name="png">A PNG up to 96 MiB and 4096 pixels per side.</param>
    /// <returns>The decoded pixels. A source with no transparency becomes opaque.</returns>
    public static DesktopImage DecodePng(ReadOnlySpan<byte> png)
    {
        var (width, height, pixels) = PngPixels.Decode(png);
        return new DesktopImage(width, height, pixels);
    }

    /// <summary>Decodes a Windows ICO image supplied as bytes.</summary>
    /// <param name="ico">An ICO file up to 16 MiB.</param>
    /// <returns>The supported frame with the highest color depth, then the largest pixel area. Ties use directory order.</returns>
    /// <remarks>Supports PNG frames and uncompressed 1-, 4-, 8-, 16-, 24- and 32-bit bitmap frames
    /// with a 40-byte bitmap header and a transparency mask. A nonzero 32-bit alpha channel takes precedence over the mask.</remarks>
    public static DesktopImage DecodeIco(ReadOnlySpan<byte> ico)
    {
        var (width, height, pixels) = IcoPixels.Decode(ico);
        return new DesktopImage(width, height, pixels);
    }
}
