using System.Xml;
using SkiaSharp;
using Svg;
using Svg.Model;
using Svg.Skia;

namespace Sharpite.Cli;

internal static class SvgIconRasterizer
{
    private const int MaxSourceSize = 4 * 1024 * 1024;
    private const int RasterSize = 1024;

    internal static byte[] Rasterize(Stream source, string? fit, bool preserveAspect = false)
    {
        if (source.Length > MaxSourceSize) throw new InvalidDataException("SVG icon source exceeds 4 MiB.");

        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxSourceSize,
        });
        var xml = new XmlDocument { XmlResolver = null };
        xml.Load(reader);
        if (xml.DocumentElement is not { LocalName: "svg", NamespaceURI: "http://www.w3.org/2000/svg" })
            throw new InvalidDataException("Icon SVG requires an SVG root element.");

        // Pass the checked XML as a new stream without a file or network base URI.
        using var content = new MemoryStream();
        xml.Save(content);
        content.Position = 0;
        using var svg = new SKSvg();
        var parameters = new SvgParameters(null, null, null, SvgDocumentLoadOptions.ForUntrustedContent());
        var picture = svg.Load(content, parameters, baseUri: null) ?? throw new InvalidDataException("Could not read the SVG icon.");
        var bounds = picture.CullRect;
        if (!float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height) || bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidDataException("SVG icon requires positive, finite dimensions.");
        if (bounds.Width != bounds.Height && fit is null)
            throw new InvalidDataException("Use a square SVG or select --fit contain or --fit cover.");

        float scale = RasterSize / (!preserveAspect && fit == "cover" ? Math.Min(bounds.Width, bounds.Height) : Math.Max(bounds.Width, bounds.Height));
        if (!float.IsFinite(scale))
            throw new InvalidDataException("SVG icon dimensions cannot be scaled to the icon size.");
        int width = preserveAspect ? Math.Max(1, (int)Math.Round(bounds.Width * scale)) : RasterSize;
        int height = preserveAspect ? Math.Max(1, (int)Math.Round(bounds.Height * scale)) : RasterSize;
        float x = (width - bounds.Width * scale) / 2 - bounds.Left * scale;
        float y = (height - bounds.Height * scale) / 2 - bounds.Top * scale;
        if (!float.IsFinite(x) || !float.IsFinite(y))
            throw new InvalidDataException("SVG icon dimensions cannot be scaled to the icon size.");
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Concat(SKMatrix.CreateScaleTranslation(scale, scale, x, y));
        surface.Canvas.DrawPicture(picture);
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }
}
