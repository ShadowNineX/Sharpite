#Requires -Version 7.3
param([switch] $BuildOnly, [switch] $Chromium, [switch] $PublishAot,
    [string] $RuntimeIdentifier = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/persisted-scopes-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/ScopeProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

Probe.Mode = args[0];
Probe.Directory = Path.GetFullPath(args[1]);
if (Probe.Mode == "pick")
{
    var child = Directory.CreateDirectory(Path.Combine(Probe.Directory, "chosen", "nested"));
    File.WriteAllText(Path.Combine(Probe.Directory, "first.txt"), "selected");
    File.WriteAllText(Path.Combine(Probe.Directory, "private.txt"), "unselected");
    File.WriteAllText(Path.Combine(child.Parent!.FullName, "inside.txt"), "inside");
    File.WriteAllText(Path.Combine(child.FullName, "deep.txt"), "deep");
}

var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.scope-probe." + Path.GetFileName(Probe.Directory), "Sharpite remembered scopes")
    .CaptureFrontendErrors().MainWindow(window =>
    {
        window.PersistPickedFileSelections().AllowFileAssets();
        if (Probe.Mode == "forgotten") return;
        window.AllowDesktop(DesktopAccess.Dialogs).AllowPickedFiles(FileRootAccess.Read | FileRootAccess.Watch)
            .AllowPickedFolders(FileRootAccess.Read, allowRecursive: Probe.Mode == "pick").AllowSaveFiles();
    });
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);

using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 85, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine($"PASS: persisted scope stage {Probe.Mode}");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin(Probe.Mode);
app.Run();

/// <summary>Exposes fixture state for the separate process launches.</summary>
public static class Probe
{
    internal static string Mode = "", Directory = "";
    internal static SmokeTest Smoke = null!;

    /// <summary>Gets the test stage and local picker path.</summary>
    [JsFunction] public static string[] State() => [Mode, Directory];

    /// <summary>Records the seed process's opaque identifiers.</summary>
    [JsFunction] public static void Record(string root, string id) =>
        File.WriteAllLines(Path.Combine(Directory, "previous.txt"), [root, id]);

    /// <summary>Gets the seed process's opaque identifiers.</summary>
    [JsFunction] public static string[] Previous() => File.ReadAllLines(Path.Combine(Directory, "previous.txt"));

    /// <summary>Completes the current process's checks.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Remembered scope probe</title>
<h1>Remembered scope probe</h1><p id="step"></p>
<script type="module">
import { desktop, finish, previous, record, state } from './sharpite/bindings.js';
const { dialogs, fs } = desktop;
const step = text => document.getElementById('step').textContent = text;
function check(test, why) { if (!test) throw new Error(why); }
async function forbidden(request) {
    try { await request; } catch (error) { if (error.message === 'forbidden') return; throw error; }
    throw new Error('A file operation escaped its scope.');
}
try {
    const [mode, initialDirectory] = await state();
    if (mode === 'pick') {
        check((await fs.restoreSelections()).length === 0, 'Expected a fresh scope file.');
        step('Open first.txt.');
        const file = await dialogs.pickFileWithAccess({ title: 'Persist File', initialDirectory });
        check(file?.name === 'first.txt' && file.persistentId, 'The file was not remembered.');
        await record(file.root, file.persistentId);
        step('Select the chosen folder.');
        const folder = await dialogs.pickFolderWithAccess({ title: 'Persist Folder', initialDirectory, recursive: true });
        check(folder?.name === 'chosen' && folder.persistentId &&
            await fs.readTextFile(folder.root, 'nested/deep.txt') === 'deep', 'The recursive folder was not remembered.');
        step('Save as saved.txt in the fixture folder.');
        const save = await dialogs.saveFileWithAccess('saved.txt', { title: 'Persist Save', initialDirectory });
        check(save?.name === 'saved.txt' && save.persistentId, 'The future destination was not remembered.');
    } else if (mode === 'restore') {
        const [oldRoot, oldId] = await previous();
        const restored = await fs.restoreSelections();
        const file = restored.find(item => item.name === 'first.txt');
        const folder = restored.find(item => item.name === 'chosen');
        const save = restored.find(item => item.name === 'saved.txt');
        check(restored.length === 3 && file?.id === oldId && file.selection.persistentId === oldId &&
            file.selection.root !== oldRoot && folder?.selection && save?.selection, 'Selections did not reopen with fresh roots.');
        await forbidden(fs.readTextFile(oldRoot, 'first.txt'));
        const { root, path } = file.selection;
        await forbidden(fs.readTextFile(root, 'private.txt'));
        check(await fs.readTextFile(root, path) === 'selected', 'The original file could not be reopened.');
        check(await fs.readTextFile(folder.selection.root, 'inside.txt') === 'inside', 'The folder grant was not restored.');
        await forbidden(fs.readTextFile(folder.selection.root, 'nested/deep.txt'));
        await fs.writeTextFile(save.selection.root, save.selection.path, 'saved after relaunch');
        await forbidden(fs.readTextFile(save.selection.root, save.selection.path));

        const asset = await fs.assetUrl(root, path);
        check(await (await fetch(asset)).text() === 'selected', 'The restored asset could not be read.');
        const handle = await fs.open(root, path);
        const watch = fs.watch(root, path);
        check((await watch.next()).value?.kind === 'ready', 'Watch could not start.');
        const watching = watch.next().then(() => false, error => error.message === 'cancelled');
        check(await fs.forgetSelection(file.id), 'The remembered file could not be revoked.');
        check(await watching, 'The watch survived revocation.');
        await forbidden(fs.readTextFile(root, path));
        await forbidden(handle.read(10));
        check((await fetch(asset)).status === 404, 'The old asset URL survived revocation.');
        check((await fs.restoreSelections()).length === 2, 'The forgotten file was restored.');
    } else if (mode === 'forgotten') {
        const [, id] = await previous();
        const restored = await fs.restoreSelections();
        check(restored.length === 2 && restored.every(item => item.id !== id && item.selection === null),
            'The forgotten file reappeared or removed permissions were restored.');
        for (const item of restored) check(await fs.forgetSelection(item.id), 'Cannot forget an inactive selection.');
        check((await fs.restoreSelections()).length === 0, 'Inactive selections were not removed.');
    } else throw new Error('Unknown fixture stage.');
    await finish(null);
} catch (error) { await finish(String(error)); }
</script>
'@

$backend = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($PublishAot) { $backend += '-p:PublishAot=true', '-p:JsonSerializerIsReflectionEnabledByDefault=false' }
dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -p:UseSharedCompilation=false -m:1 -v:q -o "$probe/published" @backend
$suffix = if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } else { '' }
$program = "$probe/published/ScopeProbe$suffix"
if ($BuildOnly) { $program; return }
$fixture = Join-Path $probe ('selection-' + [Guid]::NewGuid().ToString('N'))
foreach ($stage in 'pick', 'restore', 'forgotten') {
    $options = @($stage, $fixture)
    if ($Chromium) { $options += '--chromium' }
    Invoke-SharpiteSmoke $program $options -TimeoutSeconds 125
}
