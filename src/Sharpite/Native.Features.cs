using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

internal enum Feature
{
    Drops = 1, Progress, Badge, Flash, Backdrop, DevTools, ClearData, TitleBarTheme,
    ProgressPaused, ProgressError, AppActions, Owner, IgnoreCursorEvents, Focusable, VisibleOnAllWorkspaces,
    TaskbarVisibility
}

internal static partial class Native
{
    internal const int AbiVersion = 19;

    internal static void EnsureCompatible(Func<int> version)
    {
        const string guidance = "Rebuild the application with matching Sharpite runtime and native packages.";
        int actual;
        try { actual = version(); }
        catch (EntryPointNotFoundException ex)
        {
            throw new InvalidOperationException($"Unversioned Sharpite native adapter. {guidance}", ex);
        }
        if (actual != AbiVersion)
            throw new InvalidOperationException($"Sharpite native ABI {actual} loaded, expected {AbiVersion}. {guidance}");
    }

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)] internal static partial int sp_abi_version();
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_theme")] private static partial int sp_theme_native();
    internal static int sp_theme() => Windows ? WindowsFrame.ReadTheme() : sp_theme_native();
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_app_icon_file", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_app_icon_file_native(string path);
    internal static int sp_app_icon_file(string path) => Windows ? WindowsIcons.UseFile(path) : sp_app_icon_file_native(path);
    internal static int sp_hotkey(int index, int modifiers, string? key) => OperatingSystem.IsWindowsVersionAtLeast(10)
        ? WindowsShortcuts.Set(index, modifiers, key) : OperatingSystem.IsWindows() ? 0 : sp_hotkey_native(index, modifiers, key);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_hotkey", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_hotkey_native(int index, int modifiers, string? key);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_use_hotkey_portal(string appId);
    internal static bool UseHotkeyPortal(string appId)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try { return sp_use_hotkey_portal(appId) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_context_menu(int id, string menu);
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_extra", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_extra_native(int id, Feature feature, int value, string text);
}
