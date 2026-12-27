using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_winui_show(nint owner, nint anchor, nint menu, nint generation);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_winui_hide();
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_winui_shutdown();

    internal static TrayStatus sp_tray(string tooltip, string iconPath, string labels) => (TrayStatus)(Windows
        ? WindowsHost.SetTray(tooltip, iconPath, labels) : sp_tray_native(tooltip, iconPath, labels));

    internal static int sp_menu(int id, string labels) => Windows
        ? WindowsHost.SetMenu(id, labels) : sp_menu_native(id, labels);
}
