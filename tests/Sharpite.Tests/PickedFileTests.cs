using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the scopes issued from native picker results.</summary>
public sealed class PickedFileTests
{
    /// <summary>A native dialog capability and its matching selection policy are both required.</summary>
    [Fact]
    public async Task PickedFilePolicyAuthorizesOnlyFileOpenRoutes()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        var options = new WindowOptions("picker").AllowPickedFiles();
        var window = new Window(app, 1, options, null, null);
        var document = new Document(app.Services, app.Exports, null, "picker", _ => { }, _ => { }, owner: window);
        try
        {
            Assert.Null(window.ResolveDesktop("desktop:" + DesktopMethod.PickFileWithAccess, document));
            options.AllowDesktop(DesktopAccess.Dialogs);
            Assert.NotNull(window.ResolveDesktop("desktop:" + DesktopMethod.PickFileWithAccess, document));
            Assert.NotNull(window.ResolveDesktop("desktop:" + DesktopMethod.PickFilesWithAccess, document));
            Assert.Null(window.ResolveDesktop("desktop:" + DesktopMethod.PickFolderWithAccess, document));
            Assert.Null(window.ResolveDesktop("desktop:" + DesktopMethod.PickFoldersWithAccess, document));
            Assert.Null(window.ResolveDesktop("desktop:" + DesktopMethod.SaveFileWithAccess, document));
        }
        finally { await document.EndAsync(); }
    }

    /// <summary>A selected file grants only its filename and only to its issuing document.</summary>
    [Fact]
    public void OpenSelectionIsBoundToOneFileAndOneDocument()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-picks-");
        try
        {
            var actual = Path.Combine(fixture.FullName, "selected.txt");
            File.WriteAllText(actual, "selected");
            File.WriteAllText(Path.Combine(fixture.FullName, "sibling.txt"), "outside the grant");
            var scopes = new PickedFileScopes();
            var selected = Assert.Single(scopes.Add([actual], FileRootAccess.Read, DialogKind.OpenFile, false));
            Assert.Equal("selected.txt", selected.Path);
            Assert.Equal(selected.Path, selected.Name);
            Assert.Equal("file", selected.Kind);
            Assert.StartsWith("selection:", selected.Root);
            Assert.Equal(selected, Assert.Single(scopes.Add([actual], FileRootAccess.Read, DialogKind.OpenFile, false)));
            Assert.Null(new PickedFileScopes().Find(selected.Root, FileRootAccess.Read));
            Assert.Null(scopes.Find(selected.Root, FileRootAccess.Write));

            var root = Assert.IsType<FileRoot>(scopes.Find(selected.Root, FileRootAccess.Read));
            var path = root.Resolve(selected.Path);
            Assert.Equal("selected", File.ReadAllText(path.Absolute));
            Assert.Throws<FileRootAccessException>(() => root.Resolve("sibling.txt"));
            Assert.Throws<FileRootAccessException>(() => root.Resolve("", allowRoot: true));
            Assert.Throws<FileRootAccessException>(() => root.CheckDirectoryAccess(path));
            File.Delete(actual);
            Directory.CreateDirectory(actual);
            Assert.Throws<FileRootAccessException>(() => root.Resolve(selected.Path));
            scopes.Clear();
            Assert.Null(scopes.Find(selected.Root, FileRootAccess.Read));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>A save grant can create the selected file. Read access is independent.</summary>
    [Fact]
    public async Task SaveSelectionAllowsWritingAnAbsentDestination()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-picks-");
        try
        {
            var actual = Path.Combine(fixture.FullName, "save.txt");
            var scopes = new PickedFileScopes();
            var selected = Assert.Single(scopes.Add([actual], FileRootAccess.Write, DialogKind.SaveFile, false));
            Assert.Null(scopes.Find(selected.Root, FileRootAccess.Read));
            var root = Assert.IsType<FileRoot>(scopes.Find(selected.Root, FileRootAccess.Write));
            var path = root.Resolve(selected.Path);
            Assert.False(path.Exists);
            await FileRoot.Write(path, "saved"u8.ToArray(), FileWriteMode.Replace, TestContext.Current.CancellationToken);
            Assert.Equal("saved", File.ReadAllText(actual));
            Assert.Throws<FileRootAccessException>(() => root.Resolve("other.txt"));
            var opened = Assert.Single(scopes.Add([actual], FileRootAccess.Read, DialogKind.OpenFile, false));
            Assert.NotEqual(selected.Root, opened.Root);
            Assert.Null(scopes.Find(opened.Root, FileRootAccess.Write));
            Assert.False(scopes.Allows(FileRootAccess.ReadWrite));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Shallow folder access stops at immediate entries. Recursive access is a separate grant.</summary>
    [Fact]
    public void FolderScopeHonorsItsSelectedDepth()
    {
        var options = new WindowOptions("picker").AllowPickedFolders(FileRootAccess.Read, allowRecursive: true)
            .AllowPickedFolders(FileRootAccess.Write);
        Assert.Equal(FileRootAccess.ReadWrite, options.PickedFolderAccess);
        Assert.Equal(FileRootAccess.Read, options.RecursivePickedFolderAccess);
        var fixture = Directory.CreateTempSubdirectory("sharpite-picks-");
        try
        {
            var child = fixture.CreateSubdirectory("child");
            File.WriteAllText(Path.Combine(child.FullName, "report.txt"), "nested");
            var scopes = new PickedFileScopes();
            var shallow = Assert.Single(scopes.Add([fixture.FullName], FileRootAccess.Read, DialogKind.OpenFolder, false));
            var deep = Assert.Single(scopes.Add([fixture.FullName], FileRootAccess.Read, DialogKind.OpenFolder, true));
            Assert.NotEqual(shallow.Root, deep.Root);
            Assert.Equal("", shallow.Path);
            var shallowRoot = Assert.IsType<FileRoot>(scopes.Find(shallow.Root, FileRootAccess.Read));
            var rootPath = shallowRoot.Resolve("", allowRoot: true);
            shallowRoot.CheckDirectoryAccess(rootPath);
            Assert.Throws<FileRootAccessException>(() => shallowRoot.CheckDirectoryAccess(rootPath, includeDescendants: true));
            Assert.Throws<FileRootAccessException>(() => shallowRoot.CheckDirectoryAccess(shallowRoot.Resolve("child")));
            Assert.Throws<FileRootAccessException>(() => shallowRoot.Resolve("child/report.txt"));
            var deepRoot = Assert.IsType<FileRoot>(scopes.Find(deep.Root, FileRootAccess.Read));
            Assert.Equal("nested", File.ReadAllText(deepRoot.Resolve("child/report.txt").Absolute));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Rejects a mixed result without granting its valid prefix.</summary>
    [Fact]
    public void FailedMultipleSelectionDoesNotPublishPartialGrants()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-picks-");
        try
        {
            var actual = Path.Combine(fixture.FullName, "valid.txt");
            File.WriteAllText(actual, "valid");
            var scopes = new PickedFileScopes();
            Assert.Throws<FileNotFoundException>(() =>
                scopes.Add([actual, Path.Combine(fixture.FullName, "missing.txt")], FileRootAccess.Read, DialogKind.OpenFiles, false));
            Assert.False(scopes.Allows(FileRootAccess.Read));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>A group of selected folders grants their individual roots without granting their shared parent.</summary>
    [Fact]
    public void MultipleFoldersIssueIndependentScopes()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-picks-");
        try
        {
            var first = fixture.CreateSubdirectory("first");
            var second = fixture.CreateSubdirectory("second");
            File.WriteAllText(Path.Combine(first.FullName, "first.txt"), "first");
            File.WriteAllText(Path.Combine(second.FullName, "second.txt"), "second");
            var scopes = new PickedFileScopes();
            Assert.Throws<DirectoryNotFoundException>(() =>
                scopes.Add([first.FullName, Path.Combine(fixture.FullName, "missing")], FileRootAccess.Read, DialogKind.OpenFolders, false));
            Assert.False(scopes.Allows(FileRootAccess.Read));
            var selected = scopes.Add([first.FullName, second.FullName], FileRootAccess.Read, DialogKind.OpenFolders, false);
            Assert.Collection(selected, entry => Assert.Equal("first", entry.Name), entry => Assert.Equal("second", entry.Name));
            Assert.Equal(2, selected.Select(entry => entry.Root).Distinct().Count());
            foreach (var entry in selected)
            {
                Assert.Equal(("directory", ""), (entry.Kind, entry.Path));
                var root = Assert.IsType<FileRoot>(scopes.Find(entry.Root, FileRootAccess.Read));
                Assert.Equal(entry.Name, File.ReadAllText(root.Resolve(entry.Name + ".txt").Absolute));
                Assert.Throws<FileRootAccessException>(() => root.Resolve("../unselected.txt"));
            }
        }
        finally { fixture.Delete(recursive: true); }
    }
}
