using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Sharpite;

[SupportedOSPlatform("windows6.0.6000")]
// Dialog interfaces use the unmanaged COM ABI. Result buffers are copied before release.
internal static unsafe class WindowsDialogs // sonda-ignore: cs/unsafe-code
{
    private const int Cancelled = unchecked((int)0x800704C7);

    internal static void Alert(int id, string title, string text)
    {
        var owner = Native.sp_win32_window(id);
        if (owner == 0) return;
        PInvoke.MessageBox((HWND)owner, DesktopInput.Text(text), DesktopInput.Text(title), MESSAGEBOX_STYLE.MB_OK);
    }

    internal static string[] Show(int id, DialogKind kind, string title, string text, string? directory, string? extensions)
    {
        var owner = Native.sp_win32_window(id);
        if (owner == 0) throw new InvalidOperationException("The desktop operation failed.");
        if (kind == DialogKind.Confirm)
        {
            var answer = PInvoke.MessageBox((HWND)owner, text, title, MESSAGEBOX_STYLE.MB_OKCANCEL | MESSAGEBOX_STYLE.MB_ICONQUESTION);
            return answer switch
            {
                MESSAGEBOX_RESULT.IDOK => [""],
                MESSAGEBOX_RESULT.IDCANCEL => [],
                _ => throw new InvalidOperationException("The desktop operation failed.")
            };
        }

        IFileDialog* dialog = null;
        if (kind == DialogKind.SaveFile)
            FileSaveDialog.CreateInstance(out dialog).ThrowOnFailure();
        else if (kind is DialogKind.OpenFile or DialogKind.OpenFiles || kind.IsFolder())
        {
            IFileOpenDialog* open = null;
            FileOpenDialog.CreateInstance(out open).ThrowOnFailure();
            dialog = (IFileDialog*)open;
        }
        else throw new InvalidOperationException("The desktop operation failed.");
        try
        {
            dialog->GetOptions(out var flags);
            flags |= FILEOPENDIALOGOPTIONS.FOS_NOCHANGEDIR | FILEOPENDIALOGOPTIONS.FOS_FORCEFILESYSTEM;
            if (kind is DialogKind.OpenFile or DialogKind.OpenFiles) flags |= FILEOPENDIALOGOPTIONS.FOS_FILEMUSTEXIST;
            if (kind.IsMultiple()) flags |= FILEOPENDIALOGOPTIONS.FOS_ALLOWMULTISELECT;
            if (kind.IsFolder()) flags |= FILEOPENDIALOGOPTIONS.FOS_PICKFOLDERS;
            dialog->SetOptions(flags);
            if (title.Length != 0) dialog->SetTitle(title);
            if (kind == DialogKind.SaveFile && text.Length != 0) dialog->SetFileName(text);
            if (directory is not null && IsLocalDirectory(directory))
            {
                IShellItem* folder = null;
                if (PInvoke.SHCreateItemFromParsingName(directory, null, out folder).Succeeded)
                {
                    try { dialog->SetFolder(folder); }
                    finally { folder->Release(); }
                }
            }
            var pattern = FilterPattern(extensions);
            if (!kind.IsFolder() && pattern.Length != 0)
            {
                var label = $"Files ({pattern})";
                fixed (char* labelPtr = label, patternPtr = pattern)
                {
                    var filter = new COMDLG_FILTERSPEC { pszName = new PCWSTR(labelPtr), pszSpec = new PCWSTR(patternPtr) };
                    dialog->SetFileTypes(1, &filter);
                }
            }
            if (kind == DialogKind.OpenFile && text.Length != 0) dialog->SetFileName(text);
            try { dialog->Show((HWND)owner); }
            catch (Exception ex) when (ex.HResult == Cancelled) { return []; }
            if (!kind.IsMultiple())
            {
                IShellItem* item = null;
                dialog->GetResult(&item);
                try { return [GetPath(item)]; }
                finally { item->Release(); }
            }
            // IFileOpenDialog and IFileDialog share the inherited COM vtable prefix.
            IShellItemArray* items = null;
            ((IFileOpenDialog*)dialog)->GetResults(&items);
            try
            {
                items->GetCount(out var count);
                if (count == 0) throw new InvalidOperationException("The desktop operation failed.");
                var paths = new string[checked((int)count)];
                for (uint i = 0; i < count; i++)
                {
                    IShellItem* item = null;
                    items->GetItemAt(i, &item);
                    try { paths[i] = GetPath(item); }
                    finally { item->Release(); }
                }
                return paths;
            }
            finally { items->Release(); }
        }
        finally { dialog->Release(); }
    }

    internal static string FilterPattern(string? extensions) => string.IsNullOrEmpty(extensions)
        ? "" : string.Join(';', extensions.Split(',').Select(static extension => "*." + extension));

    private static bool IsLocalDirectory(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Network && Directory.Exists(path); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string GetPath(IShellItem* item)
    {
        PWSTR path = default;
        item->GetDisplayName(SIGDN.SIGDN_FILESYSPATH, &path);
        try { return Marshal.PtrToStringUni((nint)path.Value) ?? throw new InvalidOperationException("The desktop operation failed."); }
        finally { PInvoke.CoTaskMemFree(path.Value); }
    }
}
