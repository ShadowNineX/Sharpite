using System.Drawing.Imaging;
using System.Runtime.Versioning;
using System.Xml;
using Svg;

namespace Sharpite.Cli;

[SupportedOSPlatform("windows")]
internal static class WindowsSvgIcon
{
    private const int MaxSourceSize = 4 * 1024 * 1024;
    private const int RasterSize = 1024;

    internal static byte[] Rasterize(Stream source, string? fit)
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

        // The CLI renders self-contained images and never resolves external SVG resources.
        SvgDocument.ResolveExternalXmlEntites = ExternalType.None;
        SvgDocument.ResolveExternalElements = ExternalType.None;
        SvgDocument.ResolveExternalImages = ExternalType.None;
        var document = SvgDocument.Open(xml) ?? throw new InvalidDataException("Could not read the SVG icon.");
        var size = document.GetDimensions();
        if (!float.IsFinite(size.Width) || !float.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            throw new InvalidDataException("SVG icon requires positive, finite dimensions.");
        if (size.Width != size.Height && fit is null)
            throw new InvalidDataException("Use a square SVG or select --fit contain or --fit cover.");

        var scale = RasterSize / (double)Math.Max(size.Width, size.Height);
        int width = Math.Max(1, (int)Math.Round(size.Width * scale));
        int height = Math.Max(1, (int)Math.Round(size.Height * scale));
        using var bitmap = document.Draw(width, height) ?? throw new InvalidDataException("Could not render the SVG icon.");
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        return png.ToArray();
    }
}
