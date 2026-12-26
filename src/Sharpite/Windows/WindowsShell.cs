using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;
using Windows.Win32.UI.Shell.PropertiesSystem;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows10.0")]
// The shell uses unmanaged COM pointers. Each acquired interface is released on its owning STA.
internal static unsafe class WindowsShell // sonda-ignore: cs/unsafe-code
{
    private const string StartupMarkerPrefix = "Sharpite Startup v1 ";

    internal static void OpenUrl(string url)
    {
        if (!OpenDefault(url)) throw new InvalidOperationException("Could not open the default browser.");
    }

    internal static bool OpenDefault(string target)
    {
        // ShellExecute returns a status code in the HINSTANCE slot, never an owned library.
        fixed (char* verb = "open", address = target)
        {
            var result = PInvoke.ShellExecute(default, verb, address, default, default, SHOW_WINDOW_CMD.SW_SHOWNORMAL);
            return (nint)result > 32;
        }
    }

    internal static string LongPath(string path)
    {
        Span<char> buffer = stackalloc char[4097];
        fixed (char* source = path, result = buffer)
        {
            var length = PInvoke.GetLongPathName(source, result, (uint)buffer.Length);
            if (length == 0 || length >= buffer.Length) throw new OpenerAccessException();
            return new string(buffer[..(int)length]);
        }
    }

    internal static bool Reveal(string[] paths)
    {
        bool accepted = true;
        foreach (var group in paths.GroupBy(Path.GetDirectoryName, StringComparer.Ordinal))
        {
            // SHOpenFolderAndSelectItems takes child IDs relative to the parent for a batch.
            var items = group.ToArray();
            if (items.Length == 1) accepted &= RevealGroup(items[0], []);
            else if (group.Key is { } directory) accepted &= RevealGroup(directory, items);
            else foreach (var item in items) accepted &= RevealGroup(item, []);
        }
        return accepted;
    }

    private static bool RevealGroup(string path, string[] items)
    {
        ITEMIDLIST* folder = ParseItem(path);
        if (folder == null) return false;
        Span<nint> owned = stackalloc nint[items.Length];
        owned.Clear();
        ITEMIDLIST** children = stackalloc ITEMIDLIST*[items.Length];
        try
        {
            for (int i = 0; i < items.Length; i++)
            {
                ITEMIDLIST* item = ParseItem(items[i]);
                if (item == null) return false;
                owned[i] = (nint)item;
                children[i] = PInvoke.ILFindLastID(item);
            }
            return PInvoke.SHOpenFolderAndSelectItems(folder, (uint)items.Length, items.Length == 0 ? null : children, 0).Succeeded;
        }
        finally
        {
            foreach (var item in owned) Marshal.FreeCoTaskMem(item);
            Marshal.FreeCoTaskMem((nint)folder);
        }
    }

    private static ITEMIDLIST* ParseItem(string path)
    {
        ITEMIDLIST* item = null;
        fixed (char* name = path)
        {
            if (PInvoke.SHParseDisplayName(name, null, &item, 0, null).Succeeded) return item;
        }
        Marshal.FreeCoTaskMem((nint)item);
        return null;
    }

    internal static string? Downloads() => KnownFolder(PInvoke.FOLDERID_Downloads);

    internal static string? PublicFolder() => KnownFolder(PInvoke.FOLDERID_Public);

    private static string? KnownFolder(Guid folder)
    {
        PWSTR path = default;
        var result = PInvoke.SHGetKnownFolderPath(&folder, KNOWN_FOLDER_FLAG.KF_FLAG_DONT_VERIFY, default, &path);
        try { return result.Succeeded ? path.ToString() : null; }
        finally { Marshal.FreeCoTaskMem((nint)path.Value); }
    }

    internal static bool Startup(string path, string target, int mode) => Startup(path, target, mode, []);

    // Called on the desktop STA. Preserve shortcuts created before argument support and
    // validate the target and saved command before editing or removing newer links.
    internal static bool Startup(string path, string target, int mode, IReadOnlyList<string> arguments)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(target) || mode is < -1 or > 1)
            throw new ArgumentException("Expected an absolute shortcut path, executable path and valid startup mode.");
        var command = mode == 1 ? StartupCommandLine(arguments) : "";
        if (command.Length + target.Length + 4 > 32767)
            throw new ArgumentException("The startup command exceeds the Windows command-line limit.", nameof(arguments));
        try
        {
            ShellLink.CreateInstance(out IShellLinkW* link).ThrowOnFailure();
            try
            {
                if (CheckExisting(link, path, target, command, mode)) return mode != 0;
                if (mode != 1) return false;
                PublishStartup(path, target, command);
                return true;
            }
            finally { link->Release(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException)
        {
            throw new InvalidOperationException("The startup shortcut is inaccessible or invalid.", ex);
        }
    }

    internal static string StartupCommandLine(IReadOnlyList<string> arguments)
    {
        var command = new StringBuilder();
        foreach (var argument in arguments)
        {
            if (command.Length > 0) command.Append(' ');
            command.Append('"');
            var backslashes = 0;
            foreach (var c in argument)
            {
                if (c == '\\') backslashes++;
                else
                {
                    command.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
                    backslashes = 0;
                }
            }
            command.Append('\\', backslashes * 2).Append('"');
        }
        return command.ToString();
    }

    // Validate and remove or rename through the same locked handle.
    private static bool CheckExisting(IShellLinkW* link, string path, string target, string command, int mode)
    {
        var access = FILE_ACCESS_RIGHTS.FILE_GENERIC_READ | (mode >= 0 ? FILE_ACCESS_RIGHTS.DELETE : 0);
        using var handle = PInvoke.CreateFile(path, (uint)access, FILE_SHARE_MODE.FILE_SHARE_READ, null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT, null);
        if (handle.IsInvalid)
        {
            if ((WIN32_ERROR)Marshal.GetLastPInvokeError() is WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_PATH_NOT_FOUND)
                return false;
            throw new InvalidOperationException("Cannot access the startup shortcut.");
        }
        if (!PInvoke.GetFileInformationByHandle(handle, out var info) ||
            ((FileAttributes)info.dwFileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidOperationException("The startup shortcut is not a regular file.");

        using var file = new FileStream(handle, FileAccess.Read);
        if (file.Length is <= 0 or > 1024 * 1024) throw new InvalidOperationException("Invalid startup shortcut size.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var stream = PInvoke.SHCreateMemStream(bytes);
        if (stream == null) throw new InvalidOperationException("Cannot open startup shortcut data.");
        try
        {
            link->QueryInterface(out IPersistStream* persisted).ThrowOnFailure();
            try { persisted->Load(stream); }
            finally { persisted->Release(); }
        }
        finally { stream->Release(); }
        var previous = ReadOwnedStartupCommand(link, target);
        if (mode == 0) DeleteStartupLink(handle);
        else if (mode == 1 && !string.Equals(command, previous, StringComparison.Ordinal))
            PublishStartup(path, target, command, handle);
        return true;
    }

    private static string ReadOwnedStartupCommand(IShellLinkW* link, string target)
    {
        Span<char> buffer = new char[32768];
        fixed (char* path = buffer)
            link->GetPath(path, buffer.Length, null, (uint)SLGP_FLAGS.SLGP_RAWPATH).ThrowOnFailure();
        var length = buffer.IndexOf('\0');
        if (length < 0 || !target.AsSpan().Equals(buffer[..length], StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The startup shortcut belongs to another installation.");
        buffer.Clear();
        link->GetArguments(buffer);
        length = buffer.IndexOf('\0');
        if (length < 0) throw new InvalidOperationException("The startup shortcut argument list is too long.");
        var command = new string(buffer[..length]);

        buffer.Clear();
        fixed (char* description = buffer)
            link->GetDescription(description, buffer.Length);
        length = buffer.IndexOf('\0');
        if (length >= 0 && command.Length == 0 &&
            !buffer[..length].StartsWith(StartupMarkerPrefix, StringComparison.Ordinal))
            return command;
        if (length < 0 || !buffer[..length].SequenceEqual(StartupMarker(command).AsSpan()))
            throw new InvalidOperationException("The startup shortcut has unexpected arguments.");
        return command;
    }

    private static string StartupMarker(string command) =>
        StartupMarkerPrefix + Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(command)));

    private static void PublishStartup(string path, string target, string command, SafeFileHandle? existing = null)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            ShellLink.CreateInstance(out IShellLinkW* link).ThrowOnFailure();
            try
            {
                link->SetPath(target);
                if (command.Length > 0)
                {
                    link->SetArguments(command);
                    link->SetDescription(StartupMarker(command));
                }
                link->QueryInterface(out IPersistFile* file).ThrowOnFailure();
                try { file->Save(temporary, true); }
                finally { file->Release(); }
            }
            finally { link->Release(); }

            if (existing is null)
            {
                File.Move(temporary, path);
                return;
            }

            // Move the verified entry out of the way without releasing its handle.
            // Publish without overwrite, so a newly arrived foreign entry stays untouched.
            RenameStartupLink(existing, $"{path}.{Guid.NewGuid():N}.previous");
            try { File.Move(temporary, path); }
            catch
            {
                RenameStartupLink(existing, path);
                throw;
            }
            DeleteStartupLink(existing);
        }
        finally { File.Delete(temporary); }
    }

    private static void DeleteStartupLink(SafeFileHandle handle)
    {
        FILE_DISPOSITION_INFO disposition = new() { DeleteFile = true };
        if (!PInvoke.SetFileInformationByHandle(handle, FILE_INFO_BY_HANDLE_CLASS.FileDispositionInfo,
            MemoryMarshal.AsBytes(new ReadOnlySpan<FILE_DISPOSITION_INFO>(in disposition))))
            throw new IOException("Cannot remove the startup shortcut.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupLinkRename
    {
        internal int ReplaceIfExists;
        internal nint RootDirectory;
        internal uint FileNameLength;
        internal ushort FileName;
    }

    private static void RenameStartupLink(SafeFileHandle handle, string path)
    {
        // FILE_RENAME_INFO ends in a variable-length UTF-16 filename.
        var offset = (int)Marshal.OffsetOf<StartupLinkRename>(nameof(StartupLinkRename.FileName));
        var bytes = new byte[offset + (path.Length + 1) * sizeof(char)];
        fixed (byte* buffer = bytes)
        {
            var rename = (StartupLinkRename*)buffer;
            rename->ReplaceIfExists = 0;
            rename->RootDirectory = 0;
            rename->FileNameLength = (uint)(path.Length * sizeof(char));
            path.AsSpan().CopyTo(new Span<char>(&rename->FileName, path.Length));
        }
        if (!PInvoke.SetFileInformationByHandle(handle, FILE_INFO_BY_HANDLE_CLASS.FileRenameInfo, bytes))
            throw new IOException("Cannot safely rename the verified startup shortcut.");
    }

    internal static void SetJumpList((string Id, string Title)[] actions)
    {
        var executable = Environment.ProcessPath;
        if (executable is null || Path.GetDirectoryName(executable) is not { } directory ||
            string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new PlatformNotSupportedException("Jump List tasks require a Windows apphost.");
        try
        {
            DestinationList.CreateInstance(out ICustomDestinationList* list).ThrowOnFailure();
            try
            {
                uint slots;
                var iid = IObjectArray.IID_Guid;
                IObjectArray* removed;
                list->BeginList(&slots, &iid, (void**)&removed);
                try
                {
                    if (actions.Length > 0) AddTasks(list, actions, executable, directory);
                    list->CommitList();
                }
                catch
                {
                    list->AbortList();
                    throw;
                }
                finally { if (removed != null) removed->Release(); }
            }
            finally { list->Release(); }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw new PlatformNotSupportedException("Windows could not update this application's Jump List.", ex);
        }
    }

    private static void AddTasks(ICustomDestinationList* list, (string Id, string Title)[] actions,
        string executable, string directory)
    {
        EnumerableObjectCollection.CreateInstance(out IObjectCollection* tasks).ThrowOnFailure();
        try
        {
            foreach (var (id, title) in actions)
            {
                ShellLink.CreateInstance(out IShellLinkW* link).ThrowOnFailure();
                try
                {
                    link->SetPath(executable);
                    link->SetArguments($"--sharpite-action={id}");
                    link->SetWorkingDirectory(directory);
                    link->SetIconLocation(executable, 0);
                    SetTitle(link, title);
                    tasks->AddObject((IUnknown*)link);
                }
                finally { link->Release(); }
            }
            // IObjectCollection inherits IObjectArray.
            list->AddUserTasks((IObjectArray*)tasks);
        }
        finally { tasks->Release(); }
    }

    private static void SetTitle(IShellLinkW* link, string title)
    {
        link->QueryInterface(out IPropertyStore* properties).ThrowOnFailure();
        try
        {
            var key = PInvoke.PKEY_Title;
            fixed (char* text = title)
            {
                // SetValue copies the string. The borrowed pointer is valid only for this call.
                PROPVARIANT value = default;
                value.vt = VARENUM.VT_LPWSTR;
                value.pwszVal = text;
                properties->SetValue(&key, &value);
            }
            properties->Commit();
        }
        finally { properties->Release(); }
    }
}
