using System.Runtime.InteropServices;

namespace Sharpite;

internal enum Feature { Drops = 1, Progress, Badge, Flash, Backdrop, DevTools, ClearData, TitleBarTheme }

internal static partial class Native
{
    internal const int AbiVersion = 4;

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

    [LibraryImport(Library)] internal static partial int sp_abi_version();
    [LibraryImport(Library)] internal static partial int sp_theme();
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_app_icon_file(string path);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_hotkey(int index, int modifiers, string? key);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_startup(string shortcut, string target, int enable);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_context_menu(int id, string menu);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_extra(int id, Feature feature, int value, string text);
}
