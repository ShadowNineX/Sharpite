using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class Window
{
    /// <summary>Sets this window's icon or restores the current application icon.</summary>
    /// <param name="path">ICO path on Windows or PNG path on Linux, relative to the application base directory. Use null to restore the default.</param>
    /// <returns>Whether the icon was applied. Returns false on unsupported platforms or if the file cannot be loaded.</returns>
    public Task<bool> SetIconAsync(string? path = null)
    {
        if (path is not null) path = Path.GetFullPath(path, AppContext.BaseDirectory);
        return app.OnUiAsync(() =>
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
                return WindowsHost.Find(Id)?.SetIcon(path) == true;
            if (!OperatingSystem.IsLinux()) return false;
            try { return Native.sp_window_icon_file(Id, path) != 0; }
            catch (EntryPointNotFoundException) { return false; }
        });
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_window_icon_file(int id, string? path);
}
