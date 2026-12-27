#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and $IsWindows -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profiles.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/clear-all-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'ClearAllProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
([IO.File]::ReadAllText($project)).Replace('</Project>', '<ItemGroup><ProjectReference Include="../../src/Sharpite.WebHost/Sharpite.WebHost.csproj" /></ItemGroup></Project>') | Set-Content $project
Set-Content "$probe/Program.cs" ((@'
using Sharpite;
using Sharpite.Samples;
using System.Runtime.InteropServices;

var architecture = args.FirstOrDefault(value => value.StartsWith("--architecture=", StringComparison.Ordinal));
if (architecture is not null &&
    !architecture["--architecture=".Length..].Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
    throw new PlatformNotSupportedException($"Expected {architecture}, got {RuntimeInformation.ProcessArchitecture}.");
var builder = SharpiteApp.CreateBuilder(args);
if (!OperatingSystem.IsWindows()) builder.UseLocalhost();
using var app = builder
    .Identity("org.sharpite.probe.clear.PROBE_ID", "Clear profile probe")
    .CaptureFrontendErrors()
    .MainWindow(w => w.Profile("alpha").Navigate("/?seed-a").AllowDesktop(DesktopAccess.WebViewData))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 70, error =>
{
    if (error is null) { Console.WriteLine("PASS: completion cleared cookies, localStorage and IndexedDB only in the shared profile"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("seed-a");
app.Run();

/// <summary>Coordinates profile observations.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static string expected = "seed-a";

    /// <summary>Reports a frontend failure.</summary>
    [JsFunction]
    public static void Failed(string message) => Smoke.Fail(message);

    /// <summary>Advances the probe after a page checks its data.</summary>
    [JsFunction]
    public static void Observed(string phase) => App.Dispatch(() =>
    {
        Console.WriteLine($"Profile probe: {phase}");
        if (phase != expected) { Smoke.Fail($"Expected {expected}, got {phase}"); return; }
        switch (phase)
        {
            case "seed-a": Open("other", "beta", "seed-b"); break;
            case "seed-b": Open("peer", "alpha", "shared"); break;
            case "shared": expected = "cleared"; Smoke.WaitingFor(expected); break;
            case "cleared": Open("verify", "beta", "separate"); break;
            case "separate": Smoke.Pass(); break;
        }
    });

    private static void Open(string name, string profile, string phase)
    {
        expected = phase;
        Smoke.WaitingFor(phase);
        App.OpenWindow(name, w =>
        {
            w.Profile(profile).Navigate("/?" + phase).AllowDesktop(DesktopAccess.WebViewData);
            if (name == "peer") w.AllowFullWebViewDataClearing();
        });
    }
}
'@).Replace('PROBE_ID', $id))
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Clear profile probe</title><script type="module" src="./main.js"></script>'
Set-Content "$probe/frontend/main.js" @'
import { desktop, observed, failed } from '/sharpite/bindings.js';
const phase = location.search.slice(1);
try {
if (phase === 'seed-a') {
  if (await desktop.storage.getProfile() !== 'alpha') throw new Error('The legacy storage grant must remain available.');
  let denied = false;
  try { await desktop.storage.clearAll(); }
  catch (error) { denied = String(error).includes('forbidden'); }
  if (!denied) throw new Error('An ungranted window must be denied profile clearing.');
}
const key = 'sharpite-clear-probe';
const db = await new Promise((resolve, reject) => {
  const request = indexedDB.open(key, 1);
  request.onupgradeneeded = () => request.result.createObjectStore('values');
  request.onerror = () => reject(request.error);
  request.onsuccess = () => resolve(request.result);
});
async function transaction(mode, action) {
  return new Promise((resolve, reject) => {
    const tx = db.transaction('values', mode), request = action(tx.objectStore('values'));
    tx.oncomplete = () => resolve(request.result);
    tx.onerror = () => reject(tx.error);
    tx.onabort = () => reject(tx.error);
  });
}
const readCookie = () => document.cookie.split('; ').find(x => x.startsWith(key + '='))?.slice(key.length + 1) ?? '';
if (phase === 'seed-a' || phase === 'seed-b') {
  const value = phase === 'seed-a' ? 'alpha' : 'beta';
  localStorage.setItem(key, value);
  document.cookie = key + '=' + value + '; Max-Age=86400; Path=/; SameSite=Lax' + (location.protocol === 'https:' ? '; Secure' : '');
  await transaction('readwrite', store => store.put(value, key));
}
const expected = phase === 'cleared' ? '' : phase === 'seed-b' || phase === 'separate' ? 'beta' : 'alpha';
const values = [localStorage.getItem(key) ?? '', readCookie(), await transaction('readonly', store => store.get(key)) ?? ''];
db.close();
if (values.some(value => value !== expected)) throw new Error(`${phase}: unexpected profile storage ${JSON.stringify(values)}`);
await observed(phase);
if (phase === 'shared') {
  await desktop.storage.clearAll();
  location.search = '?cleared';
}
} catch (error) { await failed(`${phase}: ${error?.message ?? error} ${error?.stack ?? ''}`); }
'@
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$arguments = @()
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
    $arguments += "--architecture=$(($RuntimeIdentifier -split '-')[-1])"
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/ClearAllProbe$(if ($IsWindows -or $RuntimeIdentifier -like 'win-*') { '.exe' })"
if ($BuildOnly) { $exe; return }
$oldData = $env:XDG_DATA_HOME
$oldCache = $env:XDG_CACHE_HOME
try {
    if (!$IsWindows -and !$IsMacOS) {
        $env:XDG_DATA_HOME = "$probe/data"
        $env:XDG_CACHE_HOME = "$probe/cache"
        New-Item -ItemType Directory -Force $env:XDG_DATA_HOME, $env:XDG_CACHE_HOME | Out-Null
    }
    Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 100
} finally {
    $env:XDG_DATA_HOME = $oldData
    $env:XDG_CACHE_HOME = $oldCache
}
