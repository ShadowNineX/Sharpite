using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    /// <summary>Changes the running application's default icon, or restores its startup icon.</summary>
    /// <param name="path">ICO path on Windows or PNG path on Linux and macOS, relative to the application base directory; null restores the startup icon.</param>
    /// <returns>Whether the icon was applied. A failed load leaves the current icon unchanged.</returns>
    /// <remarks>Windows updates windows using the application icon without changing windows with explicit icons. Linux updates application windows; macOS updates the application and Dock icon. The tray icon and installed application metadata are unchanged.</remarks>
    public Task<bool> SetIconAsync(string? path = null)
    {
        if (path is not null) path = Path.GetFullPath(path, AppContext.BaseDirectory);
        return OnUiAsync(() =>
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return WindowsHost.SetApplicationIcon(path);
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;
            try { return Native.sp_runtime_app_icon_file(path) != 0; }
            catch (EntryPointNotFoundException) { return false; }
        });
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_runtime_app_icon_file(string? path);
}
