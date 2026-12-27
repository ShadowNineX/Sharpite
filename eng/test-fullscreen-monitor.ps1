#Requires -Version 7.3
param([switch] $BuildOnly, [string] $NativeAdapterDirectory)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/fullscreen-monitor-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'FullscreenMonitorProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.fullscreen." + Guid.NewGuid().ToString("N"), "Fullscreen monitor probe")
    .CaptureFrontendErrors()
    .MainWindow(w => w.Size(360, 240).AllowDesktop(DesktopAccess.Displays | DesktopAccess.Window)
        .AllowWindowFullscreenPlacement())
    .Window("peer", w => w.Size(220, 150).Navigate("/?peer").AllowDesktop(DesktopAccess.Window))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: selected display entered and left fullscreen, invalid point and ungranted peer rejected");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("selected fullscreen display and peer permission");
app.Run();

/// <summary>Reports the foreground permission and fullscreen checks.</summary>
public static class Probe
{
    internal static SmokeTest Smoke = null!;
    private static readonly TaskCompletionSource peer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Records the expected peer rejection.</summary>
    [JsFunction] public static void PeerDenied() => peer.TrySetResult();
    /// <summary>Waits for the separate peer test before entering fullscreen.</summary>
    [JsFunction] public static Task WaitForPeer() => peer.Task.WaitAsync(TimeSpan.FromSeconds(15));
    /// <summary>Reports the final test result.</summary>
    [JsFunction] public static void Finish(string? error)
    {
        if (error is null) Smoke.Pass();
        else Smoke.Fail(error);
    }
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Fullscreen monitor probe</title><script type="module" src="./check.js"></script>'
Set-Content "$probe/frontend/check.js" @'
import { desktop, finish, peerDenied, waitForPeer } from './sharpite/bindings.js';

const windowApi = desktop.window;
async function waitForFullscreen(expected) {
  for (let attempt = 0; attempt < 120; attempt++) {
    if ((await windowApi.getState()).isFullscreen === expected) return;
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  throw new Error(`Fullscreen did not become ${expected}`);
}

async function checkPeer() {
  try { await windowApi.setFullscreenOnMonitor(0, 0); }
  catch (error) {
    if (error.message !== 'forbidden') throw error;
    await peerDenied();
    return;
  }
  throw new Error('The peer unexpectedly had fullscreen placement permission');
}

async function checkFullscreen() {
  await waitForPeer();
  const displays = await desktop.screen.getDisplays();
  const target = displays.find(display => display.isCurrent) ?? displays.find(display => display.isPrimary) ?? displays[0];
  if (!target) throw new Error('No native display was reported');
  const { x, y, width, height } = target.bounds;
  if (await windowApi.setFullscreenOnMonitor(-2147483648, -2147483648)) throw new Error('An off-screen point was accepted');
  if (!await windowApi.setFullscreenOnMonitor(x + Math.floor(width / 2), y + Math.floor(height / 2))) {
    throw new Error('The native adapter refused a point inside the target display');
  }
  await waitForFullscreen(true);
  const active = (await desktop.screen.getDisplays()).find(display => display.isCurrent)?.bounds;
  if (!active || active.x !== x || active.y !== y || active.width !== width || active.height !== height) {
    throw new Error('Fullscreen entered on an unexpected display');
  }
  await windowApi.setFullscreen(false);
  await waitForFullscreen(false);
  await finish(null);
}

try {
  await (location.search === '?peer' ? checkPeer() : checkFullscreen());
} catch (error) {
  await finish(String(error?.message ?? error));
}
'@
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$properties = @('-m:1', '-p:UseSharedCompilation=false', '-v:q')
if ($NativeAdapterDirectory) { $properties += "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)" }
dotnet build $project -c Release @properties
$exe = "$probe/bin/Release/net11.0/FullscreenMonitorProbe$(if ($IsWindows) { '.exe' })"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe @() -TimeoutSeconds 75
