namespace Sharpite;

// Keep folder lookups available before the desktop host starts. SpecialFolder has no Downloads member.
internal static partial class UserDirectories
{
    internal static string? Downloads()
    {
        if (OperatingSystem.IsLinux()) return Xdg(DirectoryId.Downloads);
        if (OperatingSystem.IsMacOS()) return MacDownloads();
        return OperatingSystem.IsWindowsVersionAtLeast(10) ? WindowsShell.Downloads() : null;
    }
}
