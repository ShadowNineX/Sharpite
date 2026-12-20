using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

internal enum FileSelectionKind { File, Folder, Save }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FileSelection(string AbsolutePath, FileSelectionKind Kind, FileRootAccess Access, bool Recursive);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SavedFileSelection(string Store, FileSelection Selection);

internal sealed record RememberedSelection(string Id, string Name, string Kind, PickedFile? Selection);

internal sealed class PersistedFileScopes(string directory, string windowName)
{
    // This directory uses the existing prefix reserved from filesystem bindings.
    internal const string DirectoryName = ".sharpite-file-scopes";
    private const int MaxSelections = 256;
    private readonly string path = Path.IsPathFullyQualified(directory)
        ? Path.Combine(directory, DirectoryName, SharpiteApp.StorageKey(windowName) + ".json")
        : throw new DirectoryNotFoundException("The local application data directory is unavailable.");
    private string StoreKey => SharpiteApp.StorageKey(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path);

    internal static bool IsStorageAncestor(string appId, string directory)
    {
        var storage = Path.Combine(SettingsStore.AppDirectory(appId), DirectoryName);
        var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        return storage.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            Directory.Exists(storage);
    }

    internal string[] Remember(FileSelection[] selected, CancellationToken token) => WithLock(token, () =>
    {
        var records = Load();
        var ids = new string[selected.Length];
        bool changed = false;
        for (int i = 0; i < selected.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var selection = selected[i];
            var existing = records.FirstOrDefault(pair => pair.Value == selection).Key;
            if (existing is not null) { ids[i] = existing; continue; }
            if (records.Count >= MaxSelections) throw new FileRootLimitException();
            var id = Guid.NewGuid().ToString("N");
            records.Add(id, selection);
            ids[i] = id;
            changed = true;
        }
        if (changed) Save(records, token);
        return ids;
    });

    internal Dictionary<string, FileSelection> Read(CancellationToken token) => WithLock(token, Load);

    internal bool Forget(string id, CancellationToken token) => WithLock(token, () =>
    {
        if (!ValidId(id)) throw new FileRootAccessException();
        var records = Load();
        if (!records.Remove(id)) return false;
        Save(records, token);
        return true;
    });

    private static bool ValidId(string id) => id.Length == 32 && id.All(char.IsAsciiHexDigitLower);

    private Dictionary<string, FileSelection> Load()
    {
        CheckStorage();
        var values = JsonStoreFile.Load(path);
        var result = new Dictionary<string, FileSelection>(StringComparer.Ordinal);
        if (values is null) return result;
        if (values.Count > MaxSelections) throw new InvalidDataException("Too many remembered file selections.");
        var store = StoreKey;
        foreach (var (id, value) in values)
        {
            var saved = value.Deserialize(DesktopJson.Default.SavedFileSelection);
            if (!ValidId(id) || saved is null || saved.Store != store || saved.Selection is not { } entry || string.IsNullOrEmpty(entry.AbsolutePath) ||
                !Path.IsPathFullyQualified(entry.AbsolutePath) || !Enum.IsDefined(entry.Kind) ||
                entry.Recursive && entry.Kind != FileSelectionKind.Folder ||
                entry.Kind == FileSelectionKind.Save && (entry.Access & FileRootAccess.Write) == 0)
                throw new InvalidDataException("Invalid remembered file selection.");
            WindowOptions.ValidateFileAccess(entry.Access);
            result.Add(id, entry);
        }
        return result;
    }

    private void Save(Dictionary<string, FileSelection> records, CancellationToken token)
    {
        var store = StoreKey;
        var values = records.ToDictionary(pair => pair.Key,
            pair => JsonSerializer.SerializeToElement(new SavedFileSelection(store, pair.Value), DesktopJson.Default.SavedFileSelection),
            StringComparer.Ordinal);
        token.ThrowIfCancellationRequested();
        CheckStorage();
        JsonStoreFile.Save(path, JsonStoreFile.Encode(values), userOnly: true);
    }

    private void CheckStorage()
    {
        var parent = Path.GetDirectoryName(path)!;
        if (DesktopOpener.TryAttributes(Path.GetDirectoryName(parent)!, out var appDirectory) &&
            (appDirectory & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new FileRootAccessException();
        if (DesktopOpener.TryAttributes(parent, out var directoryAttributes) &&
            (directoryAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new FileRootAccessException();
        if (DesktopOpener.TryAttributes(path, out var fileAttributes) &&
            (fileAttributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
            throw new FileRootAccessException();
    }

    private T WithLock<T>(CancellationToken token, Func<T> operation)
    {
        token.ThrowIfCancellationRequested();
        var name = "Sharpite.FileScopes." + StoreKey;
        using var mutex = new Mutex(false, name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        bool owns;
        try { owns = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { owns = true; }
        if (!owns) throw new IOException("The remembered file selections are busy.");
        try
        {
            token.ThrowIfCancellationRequested();
            return operation();
        }
        finally { mutex.ReleaseMutex(); }
    }
}
