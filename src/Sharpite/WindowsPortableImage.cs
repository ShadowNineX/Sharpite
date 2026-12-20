using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;

namespace Sharpite;

internal sealed record WindowsPortableImage(string Path, uint Volume, ulong FileId, ulong LastWrite, ulong Length)
{
    [SupportedOSPlatform("windows10.0.16299")]
    internal static WindowsPortableImage? Capture(string? path)
    {
        if (path is null) return null;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!PInvoke.GetFileInformationByHandle(file, out BY_HANDLE_FILE_INFORMATION info)) return null;
            return new(path, info.dwVolumeSerialNumber, Combine(info.nFileIndexHigh, info.nFileIndexLow),
                Combine(unchecked((uint)info.ftLastWriteTime.dwHighDateTime), unchecked((uint)info.ftLastWriteTime.dwLowDateTime)),
                Combine(info.nFileSizeHigh, info.nFileSizeLow));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static ulong Combine(uint high, uint low) => ((ulong)high << 32) | low;
}
