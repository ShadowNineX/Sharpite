using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Sharpite;

// Values and field order must match rust/src/abi.rs.
internal enum WindowControl
{
    Title = 1, Size, Position, Center, Focus, Topmost, Resizable, Fullscreen,
    MinSize, MaxSize, Zoom, Back, Forward, Print, Decorations, DecorationsQuery, Navigate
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
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_control(int id, WindowControl command, int a, int b, string text);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_set_size_constraints(int id, int minWidth, int minHeight, int maxWidth, int maxHeight);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_fullscreen_on_monitor(int id, int x, int y);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_simple_fullscreen(int id, int enabled);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sp_caption_button(int id, int button, int value);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_keep_below(int id, int value);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_input_enabled(int id, int value);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_placement_geometry(int id, int relativeToTray, out PlacementGeometry geometry);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, EntryPoint = "sp_inspect")]
    private static partial int sp_inspect_native(int id, out NativeWindowInfo info);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void sp_dialog_ex(int id, DialogKind kind, string title, string text,
        string? directory, string? extensions, nint context,
        delegate* unmanaged[Cdecl]<nint, int, byte*, byte*, int, void> reply);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void sp_dialog_named_filters(int id, DialogKind kind, string title, string text,
        string? directory, string groups, nint context,
        delegate* unmanaged[Cdecl]<nint, int, byte*, byte*, int, void> reply);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial void sp_clipboard_read(nint context, delegate* unmanaged[Cdecl]<nint, int, byte*, byte*, int, void> reply);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_clipboard_write(string? text);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_clipboard_write_formats(string text, string? html, int sensitive);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_open_url(string url);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_open_path(string path);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sp_open_regular_file(string path, int access, int create);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial int sp_write_append(SafeFileHandle file, byte* bytes, int length);

    internal static void WriteAppend(SafeFileHandle file, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* buffer = bytes)
            if (sp_write_append(file, buffer, bytes.Length) != bytes.Length)
                throw new IOException("Could not append to the open file.");
    }

    [SupportedOSPlatform("windows")]
    internal static FileStream OpenAppendFile(string path, FileAccess access, FileCreateMode create)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600)) throw new PlatformNotSupportedException();
        var rights = FILE_ACCESS_RIGHTS.FILE_APPEND_DATA | FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES | FILE_ACCESS_RIGHTS.SYNCHRONIZE;
        if (access == FileAccess.ReadWrite) rights |= FILE_ACCESS_RIGHTS.FILE_GENERIC_READ;
        var mode = create switch
        {
            FileCreateMode.IfMissing => FILE_CREATION_DISPOSITION.OPEN_ALWAYS,
            FileCreateMode.Exclusive => FILE_CREATION_DISPOSITION.CREATE_NEW,
            _ => FILE_CREATION_DISPOSITION.OPEN_EXISTING
        };
        var handle = PInvoke.CreateFile(@"\\?\" + path, (uint)rights,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null, mode, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OVERLAPPED | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT, null);
        try
        {
            if (handle.IsInvalid)
                throw (WIN32_ERROR)Marshal.GetLastPInvokeError() switch
                {
                    WIN32_ERROR.ERROR_FILE_NOT_FOUND => new FileNotFoundException(),
                    WIN32_ERROR.ERROR_PATH_NOT_FOUND => new DirectoryNotFoundException(),
                    WIN32_ERROR.ERROR_ACCESS_DENIED => new UnauthorizedAccessException(),
                    _ => new IOException("Could not open the file for appending.")
                };
            if (!IsSingleLinkFile(handle)) throw new IOException("Expected a regular file with one link.");
            return new FileStream(handle, access, bufferSize: 1, isAsync: true);
        }
        catch { handle.Dispose(); throw; }
    }

    [SupportedOSPlatform("windows")]
    internal static bool IsSingleLinkFile(SafeFileHandle handle) =>
        OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600) &&
        PInvoke.GetFileInformationByHandle(handle, out var info) && info.nNumberOfLinks == 1 &&
        ((FileAttributes)info.dwFileAttributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0;


    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_reveal_paths(int count, [MarshalUsing(typeof(Utf8StringMarshaller), ElementIndirectionDepth = 1)] string[] paths);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sp_message_with_severity(int id, string title, string text, int confirm, int severity);

    internal static bool MessageWithSeverity(int id, string title, string text, bool confirm, DialogMessageKind severity)
    {
        title = DesktopInput.Text(title);
        text = DesktopInput.Text(text);
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000))
            return WindowsDialogs.ShowMessage(sp_win32_window(id), title, text, confirm, severity);
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Message dialog severity requires a supported desktop adapter.");
        try
        {
            return sp_message_with_severity(id, title, text, confirm ? 1 : 0, (int)severity) switch
            {
                1 => true,
                0 => false,
                _ => throw new InvalidOperationException("The desktop operation failed.")
            };
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native desktop adapter does not support message dialog severity.", ex);
        }
    }

    internal static string[] Dialog(int id, DialogKind kind, string title, string text, FolderDialogOptions? options = null)
    {
        var directory = options?.ValidateDirectory();
        var fileOptions = options as FileDialogOptions;
        var groups = fileOptions?.FilterGroups(kind);
        var extensions = fileOptions?.Filter(kind);
        var suggestedName = fileOptions?.ValidateSuggestedName(kind);
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000))
        {
            try
            {
                return WindowsDialogs.Show(id, kind, DesktopInput.Text(options?.Title ?? title),
                    DesktopInput.Text(suggestedName ?? text), directory, extensions, groups);
            }
            catch (COMException ex) { throw new InvalidOperationException("The desktop operation failed.", ex); }
        }
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string dialogTitle = DesktopInput.Text(options?.Title ?? title);
        string dialogText = DesktopInput.Text(text);
        if (groups is null)
            return ReadStrings(context => sp_dialog_ex(id, kind, dialogTitle, dialogText, directory, extensions, context, &OnText));
        string wire = EncodeDialogFilterGroups(groups);
        try
        {
            return ReadStrings(context => sp_dialog_named_filters(id, kind, dialogTitle, dialogText, directory, wire, context, &OnText));
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("The native adapter does not support named file dialog filters.", ex);
        }
    }

    internal static string EncodeDialogFilterGroups((string Name, string Extensions)[] groups) =>
        string.Join('\n', groups.Select(group => $"{group.Name}\t{group.Extensions}"));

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

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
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
