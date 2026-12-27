using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

internal static partial class Native
{
    internal const int TrayActivatedEvent = 29;

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_tray_activation")]
    private static partial int SetNativeTrayActivation(int enabled);

    internal static void EnableTrayActivation()
    {
        if (Windows) WindowsHost.EnableTrayActivation();
        else
        {
            try
            {
                if (SetNativeTrayActivation(1) == 0)
                    throw new InvalidOperationException("Could not configure native tray icon activation.");
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new PlatformNotSupportedException("The native desktop adapter does not support tray icon activation.", ex);
            }
        }
    }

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
