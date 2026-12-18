using System.Runtime.InteropServices;
using System.Text;

namespace Sharpite;

internal static partial class UserDirectories
{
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

    [LibraryImport("/usr/lib/libSystem.B.dylib")]
    private static partial uint sysdir_start_search_path_enumeration(uint directory, uint domain);

    [LibraryImport("/usr/lib/libSystem.B.dylib")]
    private static partial uint sysdir_get_next_search_path_enumeration(uint state, Span<byte> path);
}
