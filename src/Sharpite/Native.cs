using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

// See rust/src/abi.rs. The adapter uses cdecl, including on 32-bit Windows.
internal static unsafe partial class Native // sonda-ignore: cs/unsafe-code
{
    private const string Library = "sharpite_native";
    internal const int DocumentTitleChangedEvent = 30;

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_init(delegate* unmanaged[Cdecl]<int, int, byte*, byte*, int> events,
        delegate* unmanaged[Cdecl]<int, byte*, byte*, byte*, byte*, nint,
            delegate* unmanaged[Cdecl]<nint, int, byte*, byte*, byte*, int, NativeAssetStream*, void>, void> assets,
        delegate* unmanaged[Cdecl]<int, byte*, nint, delegate* unmanaged[Cdecl]<nint, byte*, int, int>, int> uploads);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_mac_init_with_activation_policy(delegate* unmanaged[Cdecl]<int, int, byte*, byte*, int> events,
        delegate* unmanaged[Cdecl]<int, byte*, byte*, byte*, byte*, nint,
            delegate* unmanaged[Cdecl]<nint, int, byte*, byte*, byte*, int, NativeAssetStream*, void>, void> assets,
        delegate* unmanaged[Cdecl]<int, byte*, nint, delegate* unmanaged[Cdecl]<nint, byte*, int, int>, int> uploads,
        int policy);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_get_activation_policy();

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_mac_set_activation_policy(int policy);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void sp_asset_middleware(delegate* unmanaged[Cdecl]<int, int, byte*, byte*, byte*, byte*, int, void> request,
        delegate* unmanaged[Cdecl]<int, int, void> cancel, int middleware, string names);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_asset_complete(int id, int ticket, int status, byte* mime, byte* headers,
        byte* body, int length, NativeAssetStream* stream);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_supports_upload();
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void sp_app_icon(string? entryPath, byte* image, int length);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_create_window", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_create_window_native(int id, string title, int width, int height, string url,
        string initJs, int transparent, int borderless, string profile, TitleBarTheme titleBarTheme);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_create_window_without_javascript(int id, string title, int width, int height, string url,
        string initJs, int transparent, int borderless, string profile, TitleBarTheme titleBarTheme);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_create_window_with_user_agent(int id, string title, int width, int height, string url,
        string initJs, int transparent, int borderless, string profile, TitleBarTheme titleBarTheme, string userAgent, int disablePageJavaScript);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_window_action")] private static partial void sp_window_action_native(int id, WindowAction action);
    internal static void sp_window_action(int id, WindowAction action)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) WindowsWindow.Action(id, action);
        else if (!OperatingSystem.IsWindows()) sp_window_action_native(id, action);
    }
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void sp_send(int id, string message);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_run")] private static partial void sp_run_native();
    internal static void sp_run()
    {
        if (Windows) WindowsHost.Run();
        else sp_run_native();
    }
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_wake")] private static partial void sp_wake_native();
    internal static void sp_wake()
    {
        if (Windows) WindowsHost.Wake();
        else sp_wake_native();
    }
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_quit")] private static partial void sp_quit_native();
    internal static void sp_quit()
    {
        if (Windows) WindowsHost.Quit();
        else sp_quit_native();
    }
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_show")] private static partial void sp_show_native(int id);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_hide")] private static partial void sp_hide_native(int id);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_close")] private static partial void sp_close_native(int id);
    internal static void sp_show(int id)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) WindowsWindow.Show(id);
        else if (!OperatingSystem.IsWindows()) sp_show_native(id);
    }
    internal static void sp_hide(int id)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) WindowsWindow.Hide(id);
        else if (!OperatingSystem.IsWindows()) sp_hide_native(id);
    }
    internal static void sp_close(int id)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) WindowsWindow.Close(id);
        else if (!OperatingSystem.IsWindows()) sp_close_native(id);
    }
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial void sp_reload(int id);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_tray", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_tray_native(string tooltip, string iconPath, string menu);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_menu", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_menu_native(int id, string menu);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_notify", StringMarshalling = StringMarshalling.Utf8)]
    private static partial NotificationResult sp_notify_native(string title, string body);
    internal static NotificationResult sp_notify(string title, string body) => Windows
        ? WindowsHost.Notify(title, body) : sp_notify_native(title, body);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_alert", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void sp_alert_native(int id, string title, string body);
    internal static void sp_alert(int id, string title, string body)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000)) WindowsDialogs.Alert(id, title, body);
        else if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        else sp_alert_native(id, title, body);
    }
}
