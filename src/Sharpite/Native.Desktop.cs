using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;

namespace Sharpite;

// Values and field order must match native/include/sharpite.hpp.
internal enum WindowControl
{
    Title = 1, Size, Position, Center, Focus, Topmost, Resizable, Fullscreen,
    MinSize, MaxSize, Zoom, Back, Forward, Print, Decorations, DecorationsQuery
}

internal enum DialogKind { OpenFiles = 1, OpenFolder, SaveFile, Confirm, OpenFile, OpenFolders }

internal static class DialogKinds
{
    internal static bool IsFolder(this DialogKind kind) => kind is DialogKind.OpenFolder or DialogKind.OpenFolders;
    internal static bool IsMultiple(this DialogKind kind) => kind is DialogKind.OpenFiles or DialogKind.OpenFolders;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeWindowInfo
{
    internal int X, Y, Width, Height, Visible, Focused, Minimized, Maximized,
        Fullscreen, Topmost, Resizable, Zoom, CanBack, CanForward;
}

// The native dialog and clipboard callbacks pass borrowed buffers via C function pointers.
internal static unsafe partial class Native // sonda-ignore: cs/unsafe-code
{
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_control(int id, WindowControl command, int a, int b, string text);

    [LibraryImport(Library)]
    internal static partial int sp_set_size_constraints(int id, int minWidth, int minHeight, int maxWidth, int maxHeight);

    [LibraryImport(Library)]
    internal static partial int sp_placement_geometry(int id, int relativeToTray, out PlacementGeometry geometry);

    [LibraryImport(Library, EntryPoint = "sp_inspect")]
    private static partial int sp_inspect_native(int id, out NativeWindowInfo info);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void sp_dialog_ex(int id, DialogKind kind, string title, string text,
        string? directory, string? extensions, nint context,
        delegate* unmanaged<nint, int, byte*, byte*, int, void> reply);

    [LibraryImport(Library)]
    private static partial void sp_clipboard_read(nint context, delegate* unmanaged<nint, int, byte*, byte*, int, void> reply);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_clipboard_write(string? text);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_clipboard_write_formats(string text, string? html, int sensitive);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_open_url(string url);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_open_path(string path);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_open_regular_file(string path, int access, int create);

    [SupportedOSPlatform("windows")]
    internal static bool IsSingleLinkFile(SafeFileHandle handle) =>
        OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600) &&
        PInvoke.GetFileInformationByHandle(handle, out var info) && info.nNumberOfLinks == 1 &&
        ((FileAttributes)info.dwFileAttributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0;


    [LibraryImport(Library)]
    internal static partial int sp_reveal_paths(int count, [MarshalUsing(typeof(Utf8StringMarshaller), ElementIndirectionDepth = 1)] string[] paths);

    internal static string[] Dialog(int id, DialogKind kind, string title, string text, FolderDialogOptions? options = null)
    {
        var directory = options?.ValidateDirectory();
        var extensions = (options as FileDialogOptions)?.Filter(kind);
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000))
        {
            try { return WindowsDialogs.Show(id, kind, DesktopInput.Text(options?.Title ?? title), DesktopInput.Text(text), directory, extensions); }
            catch (COMException ex) { throw new InvalidOperationException("The desktop operation failed.", ex); }
        }
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return ReadStrings(context => sp_dialog_ex(id, kind, DesktopInput.Text(options?.Title ?? title),
            DesktopInput.Text(text), directory, extensions, context, &OnText));
    }

    internal static string? ReadClipboard() => ReadStrings(context => sp_clipboard_read(context, &OnText)).SingleOrDefault();

    private sealed class Reply
    {
        internal readonly List<string> Values = [];
        internal bool Failed;
    }

    private static string[] ReadStrings(Action<nint> invoke)
    {
        var result = new Reply();
        var handle = GCHandle.Alloc(result);
        try
        {
            invoke(GCHandle.ToIntPtr(handle));
            if (result.Failed) throw new InvalidOperationException("The desktop operation failed.");
            return result.Values.ToArray();
        }
        finally { handle.Free(); }
    }

    [UnmanagedCallersOnly]
    private static void OnText(nint context, int status, byte* mime, byte* data, int length)
    {
        var result = (Reply)GCHandle.FromIntPtr(context).Target!;
        if (status == 204) return;
        if (status != 200 || length < 0 || (length != 0 && data == null))
        {
            result.Failed = true;
            return;
        }
        result.Values.Add(length == 0 ? "" : Marshal.PtrToStringUTF8((nint)data, length)!);
    }
}
