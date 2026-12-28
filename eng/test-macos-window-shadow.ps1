#Requires -Version 7.3
param([switch] $BuildOnly)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and !$IsMacOS) { throw 'The window shadow fixture requires macOS.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/macos-window-shadow-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'MacWindowShadowProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.shadow." + Guid.NewGuid().ToString("N"), "Native shadow probe")
    .CaptureFrontendErrors()
    .MainWindow(window => window.UseMacWindowShadow(false)
        .AllowDesktop(DesktopAccess.Window).AllowWindowShadowChanges())
    .Window("peer", window => window.Navigate("/?peer").AllowDesktop(DesktopAccess.Window))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: macOS shadow startup, host and frontend changes, grant denial and peer isolation");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.WindowName ?? "host"} {error.Source}: {error.Message}");
smoke.Begin("startup shadow, host and frontend changes, and peer permission");
app.Run();

/// <summary>Connects the packaged pages to the trusted window shadow checks.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static readonly TaskCompletionSource peerPermissionChecked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Records that the ungranted peer could neither read nor set its shadow.</summary>
    [JsFunction]
    public static void PeerDenied() => peerPermissionChecked.TrySetResult();

    /// <summary>Waits for the peer permission check.</summary>
    [JsFunction]
    public static Task WaitForPeer(CancellationToken cancellationToken) =>
        peerPermissionChecked.Task.WaitAsync(cancellationToken);

    /// <summary>Reads a shadow through the trusted C# API.</summary>
    [JsFunction]
    public static Task<bool?> ReadHostShadow(bool peer) =>
        App.GetWindow(peer ? "peer" : "main").GetShadowAsync();

    /// <summary>Restores the main window shadow through the trusted C# API.</summary>
    [JsFunction]
    public static Task<bool> RestoreHostShadow() => App.MainWindow.SetShadowAsync(true);

    /// <summary>Finishes with the result from the packaged pages.</summary>
    [JsFunction]
    public static void Finish(string? error)
    {
        if (error is null) Smoke.Pass();
        else Smoke.Fail(error);
    }
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Native shadow probe</title><script type="module" src="./check.js"></script>'
Set-Content "$probe/frontend/check.js" @'
import { desktop, finish, peerDenied, readHostShadow, restoreHostShadow, waitForPeer } from '/sharpite/bindings.js';

const windowApi = desktop.window;
const denied = action => action.then(() => false, error => error.message === 'forbidden');
const check = (condition, message) => { if (!condition) throw new Error(message); };

async function run() {
  if (location.search === '?peer') {
    check(await denied(windowApi.getShadow()), 'The ungranted peer could read its shadow.');
    check(await denied(windowApi.setShadow(false)), 'The ungranted peer changed its shadow.');
    await peerDenied();
    return;
  }

  check(await windowApi.getShadow() === false, 'Startup did not disable the main window shadow.');
  check(await readHostShadow(false) === false, 'The trusted API disagreed with the frontend startup state.');
  await waitForPeer();
  check(await readHostShadow(true) === true, 'The peer did not retain its default shadow.');
  check(await windowApi.setShadow(true) && await windowApi.getShadow() === true, 'The frontend could not enable the shadow.');
  check(await windowApi.setShadow(false) && await readHostShadow(false) === false, 'The frontend could not disable the native shadow.');
  check(await readHostShadow(true) === true, 'Changing the main window shadow changed the peer.');
  check(await restoreHostShadow() && await windowApi.getShadow() === true, 'The trusted API could not restore the shadow.');
  await finish(null);
}

run().catch(error => finish(String(error?.stack ?? error)));
'@

dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
$exe = "$probe/bin/Release/net11.0/MacWindowShadowProbe$(if ($IsWindows) { '.exe' })"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe @() -TimeoutSeconds 80
