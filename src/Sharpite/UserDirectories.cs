using System.Runtime.InteropServices;
using System.Text;

namespace Sharpite;

// Keep folder lookups available before the desktop host starts. SpecialFolder has no Downloads member.
internal static partial class UserDirectories
{
    // GUserDirectory constants from glib/gutils.h.
    internal enum DirectoryId { Downloads = 2, Music = 3, Videos = 7 }

    internal static string? Downloads()
    {
        if (OperatingSystem.IsLinux()) return Xdg(DirectoryId.Downloads);
        if (OperatingSystem.IsMacOS()) return MacDownloads();
        if (!OperatingSystem.IsWindows()) return null;

        const uint dontVerify = 0x4000;
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        var result = SHGetKnownFolderPath(in id, dontVerify, 0, out var path);
        try { return result == 0 ? Marshal.PtrToStringUni(path) : null; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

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

    private static string? MacDownloads()
    {
        const uint downloads = 15, userDomain = 1;
        var state = sysdir_start_search_path_enumeration(downloads, userDomain);
        Span<byte> buffer = stackalloc byte[1024]; // Darwin PATH_MAX, including the terminator.
        if (state == 0 || sysdir_get_next_search_path_enumeration(state, buffer) == 0) return null;
        var end = buffer.IndexOf((byte)0);
        if (end <= 0) return null;
        var path = Encoding.UTF8.GetString(buffer[..end]);
        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return home.Length == 0 ? null : Path.Join(home, path[2..]);
        }
        return Path.IsPathFullyQualified(path) ? path : null;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    [LibraryImport("libglib-2.0.so.0")]
    private static partial nint g_get_user_special_dir(DirectoryId folder);

    [LibraryImport("/usr/lib/libSystem.B.dylib")]
    private static partial uint sysdir_start_search_path_enumeration(uint directory, uint domain);

    [LibraryImport("/usr/lib/libSystem.B.dylib")]
    private static partial uint sysdir_get_next_search_path_enumeration(uint state, Span<byte> path);
}
