#Requires -Version 7.3
param([switch] $BuildOnly, [switch] $Chromium)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/picker-filesystem-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/PickerProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

Probe.Directory = Environment.GetEnvironmentVariable("SHARPITE_PICKER_PROBE_ROOT") ?? Path.Combine(AppContext.BaseDirectory, "picker fixture");
var chosen = Directory.CreateDirectory(Path.Combine(Probe.Directory, "chosen"));
var another = Directory.CreateDirectory(Path.Combine(Probe.Directory, "another"));
var nested = chosen.CreateSubdirectory("nested");
File.WriteAllText(Path.Combine(Probe.Directory, "first.txt"), "first");
File.WriteAllText(Path.Combine(Probe.Directory, "second.txt"), "second");
File.WriteAllText(Path.Combine(Probe.Directory, "unselected.txt"), "private");
File.WriteAllText(Path.Combine(chosen.FullName, "inside.txt"), "inside");
File.WriteAllText(Path.Combine(another.FullName, "independent.txt"), "independent");
File.WriteAllText(Path.Combine(nested.FullName, "report.txt"), "nested");
File.WriteAllBytes(Path.Combine(nested.FullName, "pixel.gif"),
    Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"));

var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.picker." + Guid.NewGuid().ToString("N"), "Sharpite picker scope probe")
    .CaptureFrontendErrors().MainWindow(window => window.AllowDesktop(DesktopAccess.Dialogs)
        .AllowPickedFiles(FileRootAccess.Read | FileRootAccess.Watch)
        .AllowPickedFolders(FileRootAccess.Read | FileRootAccess.Watch, allowRecursive: true)
        .AllowFileAssets()
        .AllowSaveFiles());
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 85, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: native file choices grant exact document-scoped filesystem access");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("the native picker and filesystem checks");
app.Run();

/// <summary>Exposes fixture locations and records results for the picker probe.</summary>
public static class Probe
{
    internal static string Directory = null!;
    internal static SmokeTest Smoke = null!;
    /// <summary>Provides the disposable folder shown in the fixture's native pickers.</summary>
    [JsFunction] public static string InitialLocation() => Directory;
    /// <summary>Reads the fixture's expected save destination for verification.</summary>
    [JsFunction] public static string SavedContents() => File.ReadAllText(Path.Combine(Directory, "export.txt"));
    /// <summary>Records a completed check.</summary>
    [JsFunction] public static void Checkpoint(string message) => Console.WriteLine(message);
    /// <summary>Completes the webview interaction.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><head><meta charset="utf-8"><title>Picker scope probe</title></head><body>
<h1>Picker scope probe</h1><p id="step"></p><script type="module">
import {desktop, initialLocation, savedContents, checkpoint, finish} from './sharpite/bindings.js';
const {dialogs, fs} = desktop;
function verify(ok, reason) { if (!ok) throw new Error(reason); }
async function forbidden(pending) {
  try { await pending; }
  catch (error) { verify(error.message === 'forbidden', `Expected forbidden, got ${error.message}`); return; }
  throw new Error('The operation escaped its picker grant.');
}
function step(text) { document.getElementById('step').textContent = text; }
async function checkAsset(file, shallow, deep) {
  const url = await fs.assetUrl(file.root, file.path);
  const parsed = new URL(url);
  verify(parsed.protocol + '//' + parsed.host !== location.protocol + '//' + location.host && !url.includes(file.path),
    'The URL exposed the filename or the document origin.');
  verify(await (await fetch(url)).text() === 'first', 'The selected asset could not be fetched.');
  const head = await fetch(url, { method: 'HEAD' });
  const headLength = head.headers.get('content-length');
  const headBody = await head.text();
  verify(head.ok && headLength === '5' && headBody === '',
    `Invalid asset HEAD response (${head.status}, Content-Length ${headLength}, body length ${headBody.length}).`);
  const range = await fetch(url, { headers: { Range: 'bytes=1-3' } });
  const contentRange = range.headers.get('content-range');
  const rangeBody = await range.text();
  verify(range.status === 206 && contentRange === 'bytes 1-3/5' && rangeBody === 'irs',
    `Invalid byte range response (${range.status}, Content-Range ${contentRange}, body ${JSON.stringify(rangeBody)}).`);
  const multipart = await fetch(url, { headers: { Range: 'bytes=0-0,-1' } });
  const parts = await multipart.text();
  verify(multipart.status === 206 && multipart.headers.get('content-type')?.startsWith('multipart/byteranges') &&
    parts.includes('bytes 0-0/5\r\n\r\nf') && parts.includes('bytes 4-4/5\r\n\r\nt'), 'Invalid multipart asset reply.');
  const pastEnd = await fetch(url, { headers: { Range: 'bytes=100-' } });
  verify(pastEnd.status === 416 && pastEnd.headers.get('content-range') === 'bytes */5', 'The unsatisfiable range was accepted.');
  await forbidden(fs.assetUrl(file.root, 'unselected.txt'));
  await forbidden(fs.assetUrl(shallow.root, 'nested/pixel.gif'));
  const image = new Image();
  const imageUrl = await fs.assetUrl(deep.root, 'nested/pixel.gif');
  image.src = imageUrl;
  await image.decode();
  verify(image.naturalWidth === 1 && image.naturalHeight === 1, 'The image asset did not render.');
  verify(await fs.revokeAssetUrl(imageUrl) && (await fetch(imageUrl)).status === 404, 'The asset URL survived revocation.');
  await checkpoint('OK: scoped asset fetch, HEAD, byte ranges, image rendering and revocation');
  return url;
}

async function exercisePickers() {
  const initialDirectory = await initialLocation();
  verify((await fs.roots()).length === 0, 'This probe expects only picker grants.');
  step('Cancel the file picker.');
  const cancelled = await dialogs.pickFileWithAccess({ title: 'Probe Cancel', initialDirectory });
  verify(cancelled === null, `Cancel returned ${JSON.stringify(cancelled)}.`);
  await forbidden(fs.readTextFile('selection:unknown', 'first.txt'));
  step('Open first.txt.');
  const first = await dialogs.pickFileWithAccess({ title: 'Probe Open', initialDirectory, extensions: ['txt'] });
  verify(first?.name === 'first.txt' && first.path === 'first.txt' && first.kind === 'file', 'Expected first.txt.');
  verify(await fs.readTextFile(first.root, first.path) === 'first', 'The selected file could not be read.');
  await forbidden(fs.readTextFile(first.root, 'unselected.txt'));
  const handle = await fs.open(first.root, first.path);
  try { verify(new TextDecoder().decode(await handle.read(16)) === 'first', 'The selection did not open a file handle.'); }
  finally { await handle.close(); }
  const watch = fs.watch(first.root, first.path);
  try { verify((await watch.next()).value?.kind === 'ready', 'Watch could not start on the selected file.'); }
  finally { await watch.return(); }
  await checkpoint('OK: opened only the selected file, including its handle and watch');

  step('Open first.txt and second.txt together.');
  const files = await dialogs.pickFilesWithAccess({ title: 'Probe Multiple', initialDirectory });
  verify(files.map(file => file.name).sort().join() === 'first.txt,second.txt', 'Expected both fixture files.');
  const contents = await Promise.all(files.map(file => fs.readTextFile(file.root, file.path)));
  verify(contents.sort().join() === 'first,second', 'The multiple selection did not grant both files.');

  step('Choose the chosen folder.');
  const shallow = await dialogs.pickFolderWithAccess({ title: 'Probe Folder', initialDirectory });
  verify(shallow?.kind === 'directory' && shallow.name === 'chosen' && shallow.path === '', 'Expected the chosen folder.');
  verify((await fs.readDir(shallow.root, '')).map(item => item.name).join() === 'inside.txt,nested', 'Wrong directory listing.');
  verify(await fs.readTextFile(shallow.root, 'inside.txt') === 'inside', 'Could not read the immediate file.');
  await forbidden(fs.readDir(shallow.root, 'nested'));
  await forbidden(fs.readTextFile(shallow.root, 'nested/report.txt'));
  await forbidden(fs.watch(shallow.root, '', true).next());

  step('Choose the chosen folder again for recursive access.');
  const deep = await dialogs.pickFolderWithAccess({ title: 'Probe Recursive', initialDirectory, recursive: true });
  verify(deep?.name === 'chosen' && deep.root !== shallow.root, 'Expected a separate recursive selection.');
  verify(await fs.readTextFile(deep.root, 'nested/report.txt') === 'nested', 'Could not read the recursive selection.');
  await forbidden(fs.readTextFile(shallow.root, 'nested/report.txt'));
  await checkpoint('OK: multiple files, shallow folder and recursive folder grants are independent');

  step('Choose another and chosen together.');
  const group = await dialogs.pickFoldersWithAccess({ title: 'Probe Group', initialDirectory });
  verify(group.map(folder => folder.name).sort().join() === 'another,chosen', 'Expected both fixture folders.');
  const collected = group.find(folder => folder.name === 'chosen');
  const independent = group.find(folder => folder.name === 'another');
  verify(collected.root === shallow.root && independent.root !== shallow.root, 'The folder group mixed independent roots.');
  verify(await fs.readTextFile(independent.root, 'independent.txt') === 'independent', 'The second folder did not get a grant.');
  await forbidden(fs.readTextFile(independent.root, '../chosen/inside.txt'));

  step('Choose another and chosen together again.');
  const rawFolders = await dialogs.pickFolders({ title: 'Probe Folder List', initialDirectory });
  verify(rawFolders.map(path => path.replaceAll('\\', '/').split('/').pop()).sort().join() === 'another,chosen',
    'The standard native picker did not return both folders.');
  await checkpoint('OK: grouped folder picks returned independent grants and standard paths');
  const asset = await checkAsset(first, shallow, deep);

  step('Save as export.txt in the fixture folder.');
  const destination = await dialogs.saveFileWithAccess('export.txt', { title: 'Probe Save', initialDirectory });
  verify(destination?.path === 'export.txt' && destination.kind === 'file', 'Expected the chosen save destination.');
  await forbidden(fs.mkdir(destination.root, destination.path));
  await forbidden(fs.writeTextFile(destination.root, 'unselected.txt', 'private'));
  await forbidden(fs.writeTextFile(first.root, first.path, 'changed'));
  await fs.writeTextFile(destination.root, destination.path, 'exported by the selected grant');
  await forbidden(fs.readTextFile(destination.root, destination.path));
  verify(await savedContents() === 'exported by the selected grant', 'The file was saved elsewhere.');
  await checkpoint('OK: the save grant writes only the selected destination');

  location.replace('./index.html?' + new URLSearchParams({ retired: first.root, asset }));
}

try {
  const params = new URLSearchParams(location.search);
  const previous = params.get('retired');
  if (previous) {
    await forbidden(fs.readTextFile(previous, 'first.txt'));
    verify((await fetch(params.get('asset'))).status === 404, 'An asset URL survived navigation.');
    await checkpoint('OK: navigation retired the picker grants');
    await finish(null);
  } else await exercisePickers();
} catch (error) { await finish(String(error)); }
</script></body></html>
'@

$buildOptions = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build "$probe/PickerProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @buildOptions
$suffix = if ($IsWindows) { '.exe' } else { '' }
$program = "$probe/bin/Release/net11.0/PickerProbe$suffix"
if ($BuildOnly) {
    Write-Output $program
    return
}
$options = @(if ($Chromium) { '--chromium' })
Invoke-SharpiteSmoke $program $options -TimeoutSeconds 125
