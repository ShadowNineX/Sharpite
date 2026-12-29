using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Controls;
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

    internal static bool ShowMessage(nint owner, string title, string text, bool confirm, DialogMessageKind? severity)
    {
        if (owner == 0) throw new InvalidOperationException("The desktop operation failed.");
        return PInvoke.MessageBox((HWND)owner, text, title, MessageStyle(confirm, severity)) switch
        {
            MESSAGEBOX_RESULT.IDOK => true,
            MESSAGEBOX_RESULT.IDCANCEL when confirm => false,
            _ => throw new InvalidOperationException("The desktop operation failed.")
        };
    }

    internal static (string Title, string Name, string Content) AboutText(AppInfo info, AboutMetadata? metadata)
    {
        var name = metadata?.Name ?? info.Name;
        var version = metadata?.Version ?? info.Version;
        if (metadata?.ShortVersion is { } shortVersion) version = $"{version} ({shortVersion})";
        var lines = new List<string> { $"Version {version}" };
        if (metadata is not null)
        {
            if (metadata.Authors is { Count: > 0 } authors) lines.Add($"Authors: {string.Join(", ", authors)}");
            if (metadata.License is { } license) lines.Add($"License: {license}");
            var website = metadata.Website?.AbsoluteUri;
            if (metadata.WebsiteLabel is { } label) website = website is null ? label : $"{label} ({website})";
            if (website is not null) lines.Add($"Website: {website}");
            if (metadata.Comments is { } comments) lines.Add($"\n{comments}");
            if (metadata.Copyright is { } copyright) lines.Add($"\n{copyright}");
        }
        return ($"About {name}", name, string.Join('\n', lines));
    }

    internal static void ShowAbout(nint owner, AppInfo info, AboutMetadata? metadata)
    {
        var (title, name, content) = AboutText(info, metadata);
        try
        {
            fixed (char* caption = title, main = name, body = content)
            {
                // TD_INFORMATION_ICON is the MAKEINTRESOURCE value for the standard information glyph.
                var icon = new PCWSTR((char*)65533);
                PInvoke.TaskDialog((HWND)owner, default, caption, main, body,
                    TASKDIALOG_COMMON_BUTTON_FLAGS.TDCBF_OK_BUTTON, icon, null).ThrowOnFailure();
                return;
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Custom manifests may load common controls v5, which does not export TaskDialog.
        }
        if (PInvoke.MessageBox((HWND)owner, $"{name}\n{content}", title,
            MessageStyle(false, DialogMessageKind.Info)) != MESSAGEBOX_RESULT.IDOK)
            throw new InvalidOperationException("The desktop operation failed.");
    }

    internal static MESSAGEBOX_STYLE MessageStyle(bool confirm, DialogMessageKind? severity)
    {
        var buttons = confirm ? MESSAGEBOX_STYLE.MB_OKCANCEL : MESSAGEBOX_STYLE.MB_OK;
        var icon = severity switch
        {
            DialogMessageKind.Info => MESSAGEBOX_STYLE.MB_ICONINFORMATION,
            DialogMessageKind.Warning => MESSAGEBOX_STYLE.MB_ICONWARNING,
            DialogMessageKind.Error => MESSAGEBOX_STYLE.MB_ICONERROR,
            null => confirm ? MESSAGEBOX_STYLE.MB_ICONQUESTION : 0,
            _ => throw new ArgumentOutOfRangeException(nameof(severity))
        };
        return buttons | icon;
    }

    internal static string[] Show(int id, DialogKind kind, string title, string text, string? directory, string? extensions,
        (string Name, string Extensions)[]? groups)
    {
        var owner = Native.sp_win32_window(id);
        if (owner == 0) throw new InvalidOperationException("The desktop operation failed.");
        if (kind == DialogKind.Confirm)
            return ShowMessage(owner, title, text, true, null) ? [""] : [];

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
            if (kind == DialogKind.SaveFile && groups is { Length: > 0 })
            {
                var first = groups[0].Extensions;
                var separator = first.IndexOf(',');
                dialog->SetDefaultExtension(separator < 0 ? first : first[..separator]);
            }
            if (!kind.IsFolder()) SetFileTypes(dialog, FilterSpecifications(extensions, groups));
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

    internal static (string Name, string Pattern)[] FilterSpecifications(string? extensions,
        (string Name, string Extensions)[]? groups)
    {
        if (groups is not null) return groups.Select(static group => (group.Name, FilterPattern(group.Extensions))).ToArray();
        var pattern = FilterPattern(extensions);
        return pattern.Length == 0 ? [] : [($"Files ({pattern})", pattern)];
    }

    private static void SetFileTypes(IFileDialog* dialog, (string Name, string Pattern)[] filters)
    {
        if (filters.Length == 0) return;
        // SetFileTypes reads the array and NUL-terminated strings during this one call.
        var strings = new char[filters.Sum(static filter => filter.Name.Length + filter.Pattern.Length + 2)];
        var specifications = stackalloc COMDLG_FILTERSPEC[filters.Length];
        fixed (char* start = strings)
        {
            var offset = 0;
            for (var index = 0; index < filters.Length; index++)
            {
                var (name, pattern) = filters[index];
                specifications[index].pszName = new PCWSTR(start + offset);
                name.AsSpan().CopyTo(strings.AsSpan(offset));
                offset += name.Length + 1;
                specifications[index].pszSpec = new PCWSTR(start + offset);
                pattern.AsSpan().CopyTo(strings.AsSpan(offset));
                offset += pattern.Length + 1;
            }
            dialog->SetFileTypes((uint)filters.Length, specifications);
        }
    }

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
