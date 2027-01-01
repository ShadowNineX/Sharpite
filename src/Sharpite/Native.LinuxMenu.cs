using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial int sp_gtk_menu_visible(int id);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial int sp_gtk_set_menu_visible(int id, int visible);

    internal static bool? GetGtkMenuVisible(int id)
    {
        try { return sp_gtk_menu_visible(id) switch { 0 => false, 1 => true, _ => null }; }
        catch (EntryPointNotFoundException) { return null; }
    }

    internal static bool SetGtkMenuVisible(int id, bool visible)
    {
        try { return sp_gtk_set_menu_visible(id, visible ? 1 : 0) == 1; }
        catch (EntryPointNotFoundException) { return false; }
    }
}
