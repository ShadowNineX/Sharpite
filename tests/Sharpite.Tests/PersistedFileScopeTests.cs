using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks durable picker grants and the boundary with ordinary app data.</summary>
public sealed class PersistedFileScopeTests
{
    /// <summary>Backend selections reject relative paths and invalid recursive or save access.</summary>
    [Fact]
    public async Task AppSelectionValidatesArgumentsBeforeOpeningStorage()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var window = new Window(app, 1, new WindowOptions("editor"), null, null);
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(() => window.RememberSelectionAsync("relative", SavedSelectionKind.File, FileRootAccess.Read, cancellationToken: token));
        var path = Path.GetFullPath("selection.txt");
        await Assert.ThrowsAsync<ArgumentException>(() => window.RememberSelectionAsync(path, SavedSelectionKind.File, FileRootAccess.Read, recursive: true, cancellationToken: token));
        await Assert.ThrowsAsync<ArgumentException>(() => window.RememberSelectionAsync(path, SavedSelectionKind.Save, FileRootAccess.Read, cancellationToken: token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => window.RememberSelectionAsync(path, SavedSelectionKind.File, FileRootAccess.Read, cancellationToken: token));
        window.Options.AllowPickedFiles().PersistPickedFileSelections();
        await Assert.ThrowsAsync<InvalidOperationException>(() => window.GetRememberedSelectionsAsync(token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => window.ForgetRememberedSelectionAsync("old", token));
    }

    /// <summary>App-selected folders persist no access beyond the current picker policy.</summary>
    [Fact]
    public void AppSelectionIsConstrainedByCurrentPolicy()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-app-selections-");
        try
        {
            var folder = fixture.CreateSubdirectory("chosen").FullName;
            var options = new WindowOptions("editor").AllowPickedFolders(FileRootAccess.Read);
            var prepared = Window.PrepareAppSelection(folder, SavedSelectionKind.Folder, FileRootAccess.ReadWrite, true, options);
            Assert.Equal(FileRootAccess.Read, prepared.Selection.Access);
            Assert.False(prepared.Selection.Recursive);
            Assert.Throws<FileRootAccessException>(() => Window.PrepareAppSelection(folder, SavedSelectionKind.Folder,
                FileRootAccess.Read, false, new WindowOptions("editor")));
            var saved = new PersistedFileScopes(fixture.FullName, "editor");
            var id = Assert.Single(saved.Remember([prepared.Selection], TestContext.Current.CancellationToken));
            var loaded = saved.Read(TestContext.Current.CancellationToken)[id];
            Assert.Null(PickedFileScopes.Restore(loaded, new WindowOptions("editor")));
            Assert.True(saved.Forget(id, TestContext.Current.CancellationToken));
        }
        finally { fixture.Delete(recursive: true); }
    }
    /// <summary>A remembered recursive grant can come back with fewer operations and a shallower scope.</summary>
    [Fact]
    public async Task ReopensWithCurrentPolicyAndRevokesDocumentScope()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-persisted-picks-");
        try
        {
            var chosen = fixture.CreateSubdirectory("chosen").FullName;
            var selection = Assert.Single(PickedFileScopes.Prepare([chosen], FileRootAccess.ReadWrite, DialogKind.OpenFolder, true));
            var token = TestContext.Current.CancellationToken;
            var store = new PersistedFileScopes(fixture.FullName, "editor");
            var id = Assert.Single(store.Remember([selection.Selection], token));
            Assert.Equal(id, Assert.Single(store.Remember([selection.Selection], token)));
            Assert.Empty(new PersistedFileScopes(fixture.FullName, "viewer").Read(token));
            var reopened = new PersistedFileScopes(fixture.FullName, "editor");
            var saved = Assert.Single(reopened.Read(token));
            Assert.Equal(id, saved.Key);
            var options = new WindowOptions("editor").AllowPickedFolders(FileRootAccess.Read);
            var prepared = Assert.IsType<PreparedFileSelection>(PickedFileScopes.Restore(saved.Value, options));
            Assert.False(prepared.Selection.Recursive);
            Assert.Equal(FileRootAccess.Read, prepared.Selection.Access);
            Assert.Null(PickedFileScopes.Restore(saved.Value, new WindowOptions("editor")));

            var current = new PickedFileScopes();
            var picked = current.Add(prepared, id);
            Assert.Equal(id, picked.PersistentId);
            var root = Assert.IsType<FileRoot>(current.Find(picked.Root, FileRootAccess.Read));
            Assert.Null(current.Find(picked.Root, FileRootAccess.Write));
            Assert.Throws<FileRootAccessException>(() => root.Resolve("nested/data.txt"));
            var assets = new FileAssets();
            File.WriteAllText(Path.Combine(chosen, "readable.txt"), "hello");
            var assetId = assets.Create(root, "readable.txt");
            Assert.Equal(200, assets.Serve(assetId, "HEAD", null, null).Status);
            Assert.True(reopened.Forget(id, token));
            await current.Revoke(id, assets.Revoke);
            Assert.Null(current.Find(picked.Root, FileRootAccess.Read));
            Assert.True(root.Lifetime.IsCancellationRequested);
            Assert.Throws<FileRootAccessException>(() => root.Resolve("readable.txt"));
            Assert.Equal(404, assets.Serve(assetId, "HEAD", null, null).Status);
            Assert.Empty(store.Read(token));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Concurrent writers to one window's scope file retain every committed selection.</summary>
    [Fact]
    public async Task ConcurrentCommitsMergeAndInvalidJsonRemainsUntouched()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-persisted-picks-");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var entries = Enumerable.Range(0, 12).Select(index =>
                new FileSelection(Path.Combine(fixture.FullName, $"save-{index}.txt"), FileSelectionKind.Save, FileRootAccess.Write, false)).ToArray();
            await Task.WhenAll(entries.Select(entry => Task.Run(
                () => new PersistedFileScopes(fixture.FullName, "editor").Remember([entry], token), token)));
            var scope = new PersistedFileScopes(fixture.FullName, "editor");
            Assert.Equal(entries.Length, scope.Read(token).Count);
            var path = Assert.Single(Directory.GetFiles(Path.Combine(fixture.FullName, PersistedFileScopes.DirectoryName)));
            var otherPath = Path.Combine(Path.GetDirectoryName(path)!, SharpiteApp.StorageKey("viewer") + ".json");
            File.Copy(path, otherPath);
            Assert.Throws<InvalidDataException>(() => new PersistedFileScopes(fixture.FullName, "viewer").Read(token));
            File.WriteAllText(path, "{");
            Assert.ThrowsAny<JsonException>(() => scope.Remember([entries[0]], token));
            Assert.Equal("{", File.ReadAllText(path));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Ordinary file roots and picker selections cannot edit the framework's stored grants.</summary>
    [Fact]
    public void PersistenceStorageIsOutsideFilesystemGrants()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-persisted-picks-");
        try
        {
            var storage = fixture.CreateSubdirectory(PersistedFileScopes.DirectoryName).FullName;
            var path = Path.Combine(storage, "editor.json");
            File.WriteAllText(path, "{}");
            Assert.Throws<FileRootAccessException>(() => new FileRoot(fixture.FullName).Resolve(PersistedFileScopes.DirectoryName + "/editor.json"));
            Assert.Throws<FileRootAccessException>(() => new FileRoot(storage).Resolve("editor.json"));
            Assert.Throws<FileRootAccessException>(() => PickedFileScopes.Prepare([path], FileRootAccess.Read, DialogKind.OpenFile, false));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Restoration skips a former folder when its path no longer resolves to the same directory.</summary>
    [Fact]
    public void MissingOrRedirectedFolderDoesNotRestore()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-persisted-picks-");
        try
        {
            var folder = fixture.CreateSubdirectory("chosen").FullName;
            var outside = fixture.CreateSubdirectory("other").FullName;
            var saved = Assert.Single(PickedFileScopes.Prepare([folder], FileRootAccess.Read, DialogKind.OpenFolder, true)).Selection;
            var options = new WindowOptions("editor").AllowPickedFolders(FileRootAccess.Read, allowRecursive: true);
            Directory.Move(folder, Path.Combine(fixture.FullName, "moved"));
            Assert.Null(PickedFileScopes.Restore(saved, options));
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(folder, outside);
                Assert.Null(PickedFileScopes.Restore(saved, options));
            }
        }
        finally { fixture.Delete(recursive: true); }
    }
}
