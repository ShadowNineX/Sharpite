using System.Text.Json.Serialization;

namespace Sharpite;

/// <summary>Options for a native folder picker.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record FolderDialogOptions
{
    /// <summary>Optional title shown by the native dialog.</summary>
    public string? Title { get; init; }

    /// <summary>Absolute local starting folder. The system chooses a location if omitted or unavailable.</summary>
    public string? InitialDirectory { get; init; }

    internal string? ValidateDirectory()
    {
        var path = InitialDirectory;
        if (path is null) return null;
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            OperatingSystem.IsWindows() && (!char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':')))
            throw new ArgumentException("Supply an absolute local directory.", nameof(InitialDirectory));
        return Path.GetFullPath(path);
    }
}

/// <summary>Options shared by single-file, multiple-file and save dialogs.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FileDialogOptions : FolderDialogOptions
{
    /// <summary>File extensions to show, such as zip or jpg. An empty list shows all files.</summary>
    public string[]? Extensions { get; init; }

    internal string? Filter(DialogKind kind)
    {
        if (Extensions is not { Length: > 0 }) return null;
        if (kind.IsFolder() || Extensions.Length > 64)
            throw new ArgumentException("Use at most 64 extensions in a file dialog.", nameof(Extensions));

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in Extensions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            var extension = value.StartsWith('.') ? value[1..] : value;
            if (extension.Length is 0 or > 32 || !extension.All(char.IsAsciiLetterOrDigit))
                throw new ArgumentException("Use extensions such as zip, without paths or wildcards.", nameof(Extensions));
            result.Add(extension.ToLowerInvariant());
        }
        return string.Join(',', result);
    }
}

public sealed partial class Window
{
    /// <summary>Opens a native file picker and returns the selected path or null on cancellation.</summary>
    public Task<string?> PickFileAsync() => PickFileAsync(new FileDialogOptions());

    /// <summary>Returns a single file path or null on cancellation.</summary>
    /// <param name="options">Dialog title, starting directory and extension filter.</param>
    public Task<string?> PickFileAsync(FileDialogOptions options) =>
        app.OnUiAsync(() => Native.Dialog(Id, DialogKind.OpenFile, "Open file", "", options).SingleOrDefault());

    /// <summary>Returns the selected paths or an empty array on cancellation.</summary>
    /// <param name="title">Dialog title.</param>
    public Task<string[]> PickFilesAsync(string title = "Open files") => PickFilesAsync(new FileDialogOptions { Title = title });

    /// <summary>Returns the selected paths or an empty array on cancellation.</summary>
    /// <param name="options">Dialog title, starting directory and extension filter.</param>
    public Task<string[]> PickFilesAsync(FileDialogOptions options) =>
        app.OnUiAsync(() => Native.Dialog(Id, DialogKind.OpenFiles, "Open files", "", options));

    /// <summary>Returns a selected folder path or null on cancellation.</summary>
    /// <param name="title">Dialog title.</param>
    public Task<string?> PickFolderAsync(string title = "Choose a folder") =>
        PickFolderAsync(new FolderDialogOptions { Title = title });

    /// <summary>Returns a selected folder path or null on cancellation.</summary>
    /// <param name="options">Dialog title and starting directory.</param>
    public Task<string?> PickFolderAsync(FolderDialogOptions options) =>
        app.OnUiAsync(() => Native.Dialog(Id, DialogKind.OpenFolder, "Choose a folder", "", options).SingleOrDefault());

    /// <summary>Returns the selected folder paths or an empty array on cancellation.</summary>
    /// <param name="title">Dialog title.</param>
    public Task<string[]> PickFoldersAsync(string title = "Choose folders") => PickFoldersAsync(new FolderDialogOptions { Title = title });

    /// <summary>Returns the selected folder paths or an empty array on cancellation.</summary>
    /// <param name="options">Dialog title and starting directory.</param>
    public Task<string[]> PickFoldersAsync(FolderDialogOptions options) =>
        app.OnUiAsync(() => Native.Dialog(Id, DialogKind.OpenFolders, "Choose folders", "", options));

    /// <summary>Asks for a destination path. The caller writes the file. Returns null on cancellation.</summary>
    /// <param name="suggestedName">Optional file name without a directory.</param>
    /// <param name="title">Dialog title.</param>
    public Task<string?> SaveFileAsync(string suggestedName = "", string title = "Save file") =>
        SaveFileAsync(suggestedName, new FileDialogOptions { Title = title });

    /// <summary>Returns a destination path or null on cancellation. The caller writes the file.</summary>
    /// <param name="suggestedName">File name without a directory.</param>
    /// <param name="options">Dialog title, starting directory and extension filter.</param>
    public Task<string?> SaveFileAsync(string suggestedName, FileDialogOptions options) =>
        app.OnUiAsync(() => Native.Dialog(Id, DialogKind.SaveFile, "Save file",
            DesktopInput.FileName(suggestedName), options).SingleOrDefault());
}
