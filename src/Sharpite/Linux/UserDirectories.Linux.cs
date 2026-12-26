using System.Runtime.InteropServices;

namespace Sharpite;

internal static partial class UserDirectories
{
    // GUserDirectory constants from glib/gutils.h.
    internal enum DirectoryId { Downloads = 2, Music = 3, Public = 5, Templates = 6, Videos = 7 }

    internal static string? Xdg(DirectoryId folder)
    {
        try
        {
            var path = Marshal.PtrToStringUTF8(g_get_user_special_dir(folder));
            return ConfiguredPath(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }
        catch (DllNotFoundException) { return null; } // A headless host may lack GLib.
    }

    // XDG uses the home directory itself to mark a disabled user directory.
    internal static string? ConfiguredPath(string? path, string home) =>
        !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) &&
        Path.TrimEndingDirectorySeparator(path) != Path.TrimEndingDirectorySeparator(home) ? path : null;

    [LibraryImport("libglib-2.0.so.0")]
    private static partial nint g_get_user_special_dir(DirectoryId folder);
}
