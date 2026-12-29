using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sharpite;

[SupportedOSPlatform("linux")]
internal static partial class LinuxNamedOpener
{
    private const string Gio = "libgio-2.0.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";

    internal static bool OpenPath(string desktopFile, string path, CancellationToken cancellationToken = default,
        Action? beforeInvoke = null) =>
        IsAbsolutePath(path) && Open(desktopFile, path, uri: false, cancellationToken, beforeInvoke);

    internal static bool OpenUri(string desktopFile, string uri, CancellationToken cancellationToken = default)
    {
        var separator = uri.IndexOf(':');
        return separator > 0 && !uri.Any(char.IsControl) && Uri.CheckSchemeName(uri[..separator]) &&
            Uri.TryCreate(uri, UriKind.Absolute, out _) && Open(desktopFile, uri, uri: true, cancellationToken);
    }

    private static bool IsAbsolutePath(string path) => !path.Contains('\0') && Path.IsPathFullyQualified(path);

    private static bool Open(string desktopFile, string target, bool uri, CancellationToken cancellationToken,
        Action? beforeInvoke = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsAbsolutePath(desktopFile) || !desktopFile.EndsWith(".desktop", StringComparison.Ordinal)) return false;

        var app = DesktopAppFromFilename(desktopFile);
        if (app == 0) return false;
        try
        {
            var acceptsUris = SupportsUris(app) != 0;
            if (!acceptsUris && (uri || SupportsFiles(app) == 0)) return false;

            var item = uri ? Marshal.StringToCoTaskMemUTF8(target) : FileFromPath(target);
            if (item == 0) return false;
            try
            {
                var list = Prepend(0, item);
                try
                {
                    // Loading the entry can do I/O. Recheck file authorization before the native handoff.
                    if (beforeInvoke is not null)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        beforeInvoke();
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    return (uri ? LaunchUris(app, list, 0, 0) : LaunchFiles(app, list, 0, 0)) != 0;
                }
                finally { FreeList(list); }
            }
            finally
            {
                if (uri) Marshal.FreeCoTaskMem(item);
                else Unref(item);
            }
        }
        finally { Unref(app); }
    }

    [LibraryImport(Gio, EntryPoint = "g_desktop_app_info_new_from_filename", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint DesktopAppFromFilename(string filename);

    [LibraryImport(Gio, EntryPoint = "g_file_new_for_path", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint FileFromPath(string path);

    [LibraryImport(Gio, EntryPoint = "g_app_info_supports_files")]
    private static partial int SupportsFiles(nint app);

    [LibraryImport(Gio, EntryPoint = "g_app_info_supports_uris")]
    private static partial int SupportsUris(nint app);

    [LibraryImport(Gio, EntryPoint = "g_app_info_launch")]
    private static partial int LaunchFiles(nint app, nint files, nint context, nint error);

    [LibraryImport(Gio, EntryPoint = "g_app_info_launch_uris")]
    private static partial int LaunchUris(nint app, nint uris, nint context, nint error);

    [LibraryImport(GLib, EntryPoint = "g_list_prepend")]
    private static partial nint Prepend(nint list, nint item);

    [LibraryImport(GLib, EntryPoint = "g_list_free")]
    private static partial void FreeList(nint list);

    [LibraryImport(GObject, EntryPoint = "g_object_unref")]
    private static partial void Unref(nint instance);
}
