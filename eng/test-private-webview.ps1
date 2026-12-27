#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $WithSharedWebView2Folder,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and $IsWindows -and $env:WEBVIEW2_USER_DATA_FOLDER) {
    throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profiles.'
}
if ($WithSharedWebView2Folder -and !$IsWindows) { throw 'The shared WebView2 folder check requires Windows.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/private-webview-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'PrivateWebViewProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
([IO.File]::ReadAllText($project)).Replace('</Project>', '<ItemGroup><ProjectReference Include="../../src/Sharpite.WebHost/Sharpite.WebHost.csproj" /></ItemGroup></Project>') | Set-Content $project
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (args.FirstOrDefault(value => value.StartsWith("--architecture=", StringComparison.Ordinal)) is { } architecture &&
    !architecture["--architecture=".Length..].Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
    throw new PlatformNotSupportedException($"Expected {architecture}, got {RuntimeInformation.ProcessArchitecture}.");

var builder = SharpiteApp.CreateBuilder(args);
if (!OperatingSystem.IsWindows()) builder.UseLocalhost();
using var app = builder
    .Identity("org.sharpite.probe.private.PROBE_ID", "Private browser session probe")
    .CaptureFrontendErrors()
    .MainWindow(w => w.Profile("same-name").Navigate("/?normal"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 70, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: private webviews isolated cookies, localStorage and IndexedDB between same-named windows and after reopen");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("normal");
app.Run();

/// <summary>Coordinates browser session isolation checks.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static string expected = "normal";

    /// <summary>Reports a frontend assertion failure.</summary>
    [JsFunction]
    public static void Failed(string message) => Smoke.Fail(message);

    /// <summary>Advances the test after the browser verifies its storage.</summary>
    [JsFunction]
    public static void Observed(string phase) => App.Dispatch(() =>
    {
        if (phase != expected) { Smoke.Fail($"Expected {expected}, got {phase}."); return; }
        Console.WriteLine($"Private browser probe: {phase}");
        switch (phase)
        {
            case "normal": Open("private", "private-seed", true); break;
            case "private-seed": Open("private-peer", "private-peer", true); break;
            case "private-peer":
                App.GetWindow("private-peer").Close();
                var previous = App.GetWindow("private");
                previous.Closed += () => Open("private", "private-reopen", true);
                previous.Close();
                break;
            case "private-reopen": Open("normal-peer", "normal-peer", false); break;
            case "normal-peer": Smoke.Pass(); break;
        }
    });

    private static void Open(string name, string phase, bool privateSession)
    {
        expected = phase;
        Smoke.WaitingFor(phase);
        App.OpenWindow(name, w => w.Profile("same-name").Navigate("/?" + phase)
            .UsePrivateBrowserSession().UsePrivateBrowserSession(privateSession));
    }
}
'@).Replace('PROBE_ID', $id))
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Private browser session probe</title><script type="module" src="./main.js"></script>'
Set-Content "$probe/frontend/main.js" @'
import { observed, failed } from '/sharpite/bindings.js';
const phase = location.search.slice(1);
const key = 'sharpite-private-session';
const readCookie = () => document.cookie.split('; ').find(x => x.startsWith(key + '='))?.slice(key.length + 1) ?? '';
try {
  const db = await new Promise((resolve, reject) => {
    const request = indexedDB.open(key, 1);
    request.onupgradeneeded = () => request.result.createObjectStore('values');
    request.onerror = () => reject(request.error);
    request.onsuccess = () => resolve(request.result);
  });
  const transaction = (mode, action) => new Promise((resolve, reject) => {
    const tx = db.transaction('values', mode);
    const request = action(tx.objectStore('values'));
    tx.oncomplete = () => resolve(request.result);
    tx.onerror = () => reject(tx.error);
    tx.onabort = () => reject(tx.error);
  });
  const check = async expected => {
    const values = [localStorage.getItem(key) ?? '', readCookie(), await transaction('readonly', store => store.get(key)) ?? ''];
    if (values.some(value => value !== expected)) {
      throw new Error('Expected ' + JSON.stringify(expected) + ', got ' + JSON.stringify(values));
    }
  };
  await check(phase === 'normal-peer' ? 'normal' : '');
  if (phase === 'normal' || phase === 'private-seed') {
    localStorage.setItem(key, phase);
    document.cookie = key + '=' + phase + '; Max-Age=86400; Path=/; SameSite=Lax' + (location.protocol === 'https:' ? '; Secure' : '');
    await transaction('readwrite', store => store.put(phase, key));
    await check(phase);
  }
  db.close();
  await observed(phase);
} catch (error) {
  await failed(phase + ': ' + (error?.stack ?? error));
}
'@

$arguments = @()
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
    $arguments += "--architecture=$(($RuntimeIdentifier -split '-')[-1])"
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/PrivateWebViewProbe$(if ($IsWindows -or $RuntimeIdentifier -like 'win-*') { '.exe' })"
if ($BuildOnly) { $exe; return }
$isolated = @{}
if ($WithSharedWebView2Folder) { $isolated.WEBVIEW2_USER_DATA_FOLDER = "$probe/webview2" }
if ($IsLinux) {
    $isolated.XDG_DATA_HOME = "$probe/data"
    $isolated.XDG_CACHE_HOME = "$probe/cache"
    New-Item -ItemType Directory $isolated.XDG_DATA_HOME, $isolated.XDG_CACHE_HOME | Out-Null
}
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 100 -Environment $isolated
