using System.Runtime.InteropServices;

namespace Sharpite;

// See native/include/sharpite.hpp. The desktop targets all use the platform's 64-bit C calling convention.
internal static unsafe partial class Native
{
    private const string Library = "sharpite_native";

    [LibraryImport(Library)]
    internal static partial int sp_init(delegate* unmanaged<int, int, byte*, byte*, int> events,
        delegate* unmanaged<int, byte*, nint, delegate* unmanaged<nint, int, byte*, byte*, int, void>, void> assets);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_create_window(int id, string title, int width, int height, string url,
        string initJs, int transparent, int borderless);
    [LibraryImport(Library)] internal static partial void sp_window_action(int id, WindowAction action);
    [LibraryImport(Library)] internal static partial void sp_maximize_region(int id, int left, int top, int right, int bottom, int toggle);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void sp_send(int id, string message);
    [LibraryImport(Library)] internal static partial void sp_run();
    [LibraryImport(Library)] internal static partial void sp_wake();
    [LibraryImport(Library)] internal static partial void sp_quit();
    [LibraryImport(Library)] internal static partial void sp_show(int id);
    [LibraryImport(Library)] internal static partial void sp_hide(int id);
    [LibraryImport(Library)] internal static partial void sp_close(int id);
    [LibraryImport(Library)] internal static partial void sp_reload(int id);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_tray(string tooltip, string iconPath, string menu);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_menu(int id, string menu);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void sp_notify(string title, string body);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void sp_alert(int id, string title, string body);
    [LibraryImport(Library)]
    private static partial void sp_pick_file(int id, nint context,
        delegate* unmanaged<nint, int, byte*, byte*, int, void> reply);

    internal static string? PickFile(int id)
    {
        var result = new StrongBox();
        var handle = GCHandle.Alloc(result);
        try { sp_pick_file(id, GCHandle.ToIntPtr(handle), &OnPicked); return result.Path; }
        finally { handle.Free(); }
    }
    private sealed class StrongBox { public string? Path; }
    [UnmanagedCallersOnly]
    private static void OnPicked(nint context, int status, byte* mime, byte* data, int length)
    {
        if (status == 200 && data != null && length > 0 && GCHandle.FromIntPtr(context).Target is StrongBox result)
            result.Path = Marshal.PtrToStringUTF8((nint)data, length);
    }
}
