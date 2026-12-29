using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

internal static unsafe partial class Native // sonda-ignore: cs/unsafe-code -- GTK synchronously copies the bounded RGBA buffer.
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial int sp_gtk_about_available();

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_gtk_show_about(int ownerId, int allowOwnerless, string name, string version,
        string? comments, string? copyright, string? website, string? websiteLabel,
        int width, int height, byte* pixels, int length);

    internal static bool GtkAboutAvailable
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return false;
            try { return sp_gtk_about_available() != 0; }
            catch (EntryPointNotFoundException) { return false; }
            catch (DllNotFoundException) { return false; }
        }
    }

    internal static (string Name, string Version, string? Comments) GtkAboutText(AppInfo info, AboutMetadata? metadata)
    {
        var name = metadata?.Name ?? info.Name;
        var version = metadata?.Version ?? info.Version;
        if (metadata?.ShortVersion is { } shortVersion) version = $"{version} ({shortVersion})";
        if (metadata is null) return (name, version, null);
        var sections = new List<string>();
        if (metadata.Comments is { } comments) sections.Add(comments);
        if (metadata.Authors is { Count: > 0 } authors) sections.Add($"Authors: {string.Join(", ", authors)}");
        if (metadata.License is { } license) sections.Add($"License: {license}");
        if (metadata.Credits is { } credits) sections.Add(credits);
        return (name, version, sections.Count == 0 ? null : string.Join("\n\n", sections));
    }

    internal static bool ShowGtkAbout(int ownerId, bool allowOwnerless, AppInfo info, AboutMetadata? metadata)
    {
        var (name, version, comments) = GtkAboutText(info, metadata);
        var icon = metadata?.Icon;
        var pixels = icon is null ? ReadOnlySpan<byte>.Empty : icon.Rgba.Span;
        fixed (byte* pointer = pixels)
        {
            return sp_gtk_show_about(ownerId, allowOwnerless ? 1 : 0, name, version, comments, metadata?.Copyright,
                metadata?.Website?.AbsoluteUri, metadata?.WebsiteLabel, icon?.Width ?? 0, icon?.Height ?? 0,
                pointer, pixels.Length) != 0;
        }
    }
}
