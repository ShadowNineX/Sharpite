using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial int sp_mac_content_protection_get(int id);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial int sp_mac_content_protection_set(int id, int enabled);

    internal static bool? MacContentProtectionGet(int id)
    {
        try { return sp_mac_content_protection_get(id) switch { 0 => false, 1 => true, _ => null }; }
        catch (EntryPointNotFoundException) { return null; }
    }

    internal static bool MacContentProtectionSet(int id, bool enabled)
    {
        try { return sp_mac_content_protection_set(id, enabled ? 1 : 0) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }
}
