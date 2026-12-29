using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

internal static unsafe partial class Native // sonda-ignore: cs/unsafe-code -- AppKit receives a bounded, pinned RGBA buffer for this synchronous call.
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_mac_show_about(string? name, string? version, string? shortVersion,
        string? copyright, string? credits, int width, int height, byte* pixels, int length);

    internal static void ShowMacAbout(AboutMetadata metadata)
    {
        var icon = metadata.Icon;
        var pixels = icon is null ? ReadOnlySpan<byte>.Empty : icon.Rgba.Span;
        fixed (byte* pointer = pixels)
        {
            if (sp_mac_show_about(metadata.Name, metadata.Version, metadata.ShortVersion, metadata.Copyright,
                metadata.Credits, icon?.Width ?? 0, icon?.Height ?? 0, pointer, pixels.Length) == 0)
                throw new InvalidOperationException("The desktop operation failed.");
        }
    }
}
