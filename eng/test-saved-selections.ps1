#Requires -Version 7.3
param([switch] $Chromium)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted') {
    throw 'This live probe requires a disposable GitHub-hosted runner.'
}
. "$PSScriptRoot/smoke.ps1"
$root = (Resolve-Path "$PSScriptRoot/..").Path
$id = 'org.sharpite.probe.saved.' + [Guid]::NewGuid().ToString('N')
$probe = "$root/artifacts/saved-selections-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/chosen" | Out-Null
Set-Content -LiteralPath "$probe/chosen/note.txt" -Value 'temporary probe data' -NoNewline
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/SavedProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

if (args.Length < 2) throw new ArgumentException("Expected the fixture path and app identity.");
Probe.Path = System.IO.Path.GetFullPath(args[0]);
var builder = SharpiteApp.CreateBuilder(args).Identity(args[1], "Saved selections probe")
    .MainWindow(w => w.AllowPickedFolders(FileRootAccess.Read).PersistPickedFileSelections().AllowFileAssets());
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.CaptureFrontendErrors().Build();
Probe.App = app;
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null) { Console.WriteLine("PASS: backend saved selection restoration and live revocation"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => { if (error.Source is "frontend" or "callback" or "native" or "webview" or "chromium") smoke.Fail(error.Source); };
app.WindowReady += window => { if (window.Name == "main") smoke.Begin("saved selection checks"); };
app.Run();

/// <summary>Exercises the backend selection API.</summary>
public static class Probe
{
    internal static string Path = "";
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    /// <summary>Persists and inspects a temporary folder.</summary>
    /// <param name="token">Cancels the operation.</param>
    [JsFunction] public static async Task<string> Remember(CancellationToken token)
    {
        var window = App.MainWindow;
        var id = await window.RememberSelectionAsync(Path, SavedSelectionKind.Folder, FileRootAccess.ReadWrite, true, token);
        var item = (await window.GetRememberedSelectionsAsync(token)).Single();
        if (item.Id != id || item.Path != Path || item.Access != FileRootAccess.Read || item.Recursive || !item.Available)
            throw new InvalidOperationException("Unexpected backend policy intersection.");
        return id;
    }
    /// <summary>Revokes a stored selection.</summary>
    /// <param name="id">The selection identifier.</param>
    /// <param name="token">Cancels the operation.</param>
    [JsFunction] public static async Task<bool> Forget(string id, CancellationToken token)
    {
        var window = App.MainWindow;
        var removed = await window.ForgetRememberedSelectionAsync(id, token);
        return removed && (await window.GetRememberedSelectionsAsync(token)).Count == 0;
    }
    /// <summary>Completes the probe.</summary>
    /// <param name="error">An error, or null on success.</param>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><script type="module">
import { desktop, remember, forget, finish } from './sharpite/bindings.js';
try {
  const id = await remember();
  const entries = await desktop.fs.restoreSelections();
  const selection = entries.find(entry => entry.id === id)?.selection;
  if (!selection || await desktop.fs.readTextFile(selection.root, 'note.txt') !== 'temporary probe data') throw Error('restore');
  const handle = await desktop.fs.open(selection.root, 'note.txt');
  const asset = await desktop.fs.assetUrl(selection.root, 'note.txt');
  if (await (await fetch(asset)).text() !== 'temporary probe data') throw Error('asset');
  if (!await forget(id)) throw Error('forget');
  if ((await desktop.fs.restoreSelections()).some(entry => entry.id === id)) throw Error('still stored');
  if (await desktop.fs.readTextFile(selection.root, 'note.txt').then(() => true, () => false)) throw Error('root survived');
  if (await handle.read(1).then(() => true, () => false)) throw Error('handle survived');
  if ((await fetch(asset)).status !== 404) throw Error('asset survived');
  await finish(null);
} catch (error) { await finish(String(error)); }
</script>
'@
$special = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData, [Environment+SpecialFolderOption]::DoNotVerify)
$parent = [IO.Path]::GetFullPath((Join-Path $special 'Sharpite'))
$key = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($id)))
$settings = [IO.Path]::GetFullPath((Join-Path $parent $key))
if ([IO.Path]::GetDirectoryName($settings) -cne $parent -or (Test-Path -LiteralPath $settings)) {
    throw 'Refusing to overwrite an existing application data directory.'
}
try {
    $buildOptions = @()
    if ($Chromium) { $buildOptions += '-p:SharpiteBundleChromium=true' }
    dotnet build "$probe/SavedProbe.csproj" -c Debug -p:UseSharedCompilation=false -warnaserror @buildOptions
    $app = "$probe/bin/Debug/net11.0/SavedProbe.dll"
    $options = @($app, "$probe/chosen", $id)
    if ($Chromium) { $options += '--chromium' }
    Invoke-SharpiteSmoke dotnet $options -TimeoutSeconds 75
} finally {
    if (Test-Path -LiteralPath $settings) {
        $directory = Get-Item -LiteralPath $settings -Force
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Refusing to remove a linked app data directory.' }
        if (@(Get-ChildItem -LiteralPath $settings -Force -Recurse | Where-Object {
            $_.Attributes -band [IO.FileAttributes]::ReparsePoint
        }).Count) { throw 'Refusing to remove app data containing links or junctions.' }
        Remove-Item -LiteralPath $settings -Recurse -Force
    }
}
