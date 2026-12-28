#Requires -Version 7.3
param([switch] $BuildOnly, [switch] $Simple, [switch] $DisplayLookupOnly, [string] $NativeAdapterDirectory, [string] $RuntimeIdentifier)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/fullscreen-monitor-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'FullscreenMonitorProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

const string ridArgument = "--expect-rid=";
var expectedRid = args.FirstOrDefault(value => value.StartsWith(ridArgument, StringComparison.Ordinal))?[ridArgument.Length..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");

var simple = args.Contains("--simple", StringComparer.Ordinal);
var displayLookupOnly = args.Contains("--display-lookup-only", StringComparer.Ordinal);
var mode = displayLookupOnly ? "lookup" : simple ? "simple" : "full";
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.fullscreen." + Guid.NewGuid().ToString("N"), "Fullscreen monitor probe")
    .CaptureFrontendErrors()
    .MainWindow(w => w.Size(360, 240).AllowDesktop(DesktopAccess.Displays | DesktopAccess.Window)
        .AllowWindowFullscreenPlacement().AllowWindowSimpleFullscreen()
        .Navigate($"/?{mode}"))
    .Window("peer", w => w.Size(220, 150).Navigate($"/?peer&{mode}")
        .AllowDesktop(DesktopAccess.Window))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine(displayLookupOnly
            ? "PASS: display lookup matched native geometry, returned null off-screen and denied the ungranted peer"
            : simple
            ? "PASS: simple fullscreen entry, exit, frame restore and ungranted peer rejection"
            : "PASS: selected display entered and left fullscreen, invalid point and ungranted peer rejected");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin(displayLookupOnly ? "display lookup and peer permission" :
    simple ? "simple fullscreen and peer permission" : "selected fullscreen display and peer permission");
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
const mode = new URLSearchParams(location.search);
async function waitForFullscreen(expected) {
  for (let attempt = 0; attempt < 120; attempt++) {
    if ((await windowApi.getState()).isFullscreen === expected) return;
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  throw new Error(`Fullscreen did not become ${expected}`);
}

async function checkPeer() {
  try {
    await desktop.screen.getDisplayAt(0, 0);
    throw new Error('The peer unexpectedly had display lookup permission');
  } catch (error) {
    if (error.message !== 'forbidden') throw error;
  }
  if (mode.has('lookup')) {
    await peerDenied();
    return;
  }
  try {
    if (mode.has('simple')) await windowApi.setSimpleFullscreen(true);
    else await windowApi.setFullscreenOnMonitor(0, 0);
  }
  catch (error) {
    if (error.message !== 'forbidden') throw error;
    await peerDenied();
    return;
  }
  throw new Error('The peer unexpectedly had fullscreen placement permission');
}

async function checkDisplayLookup() {
  const displays = (await desktop.screen.getDisplays()).filter(({ bounds }) => bounds.width > 0 && bounds.height > 0);
  if (!displays.length) throw new Error('No native display was reported');
  for (const { bounds } of displays) {
    const x = bounds.x + Math.floor(bounds.width / 2);
    const y = bounds.y + Math.floor(bounds.height / 2);
    const match = await desktop.screen.getDisplayAt(x, y);
    if (!match || !displays.some(display => JSON.stringify(display) === JSON.stringify(match))) {
      throw new Error('Display lookup did not return a display from native enumeration');
    }
    const area = match.bounds;
    if (x < area.x || y < area.y || x >= area.x + area.width || y >= area.y + area.height) {
      throw new Error('Display lookup returned a rectangle outside the point');
    }
  }
  if (await desktop.screen.getDisplayAt(-2147483648, -2147483648) !== null) {
    throw new Error('Display lookup accepted an off-display point');
  }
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

async function checkSimpleFullscreen() {
  await waitForPeer();
  const normal = await windowApi.getState();
  if (!await windowApi.setSimpleFullscreen(true)) throw new Error('Simple fullscreen entry was rejected');
  await waitForFullscreen(true);
  if (!await windowApi.setSimpleFullscreen(true)) throw new Error('Repeated simple fullscreen entry was rejected');
  if (!await windowApi.setSimpleFullscreen(false)) throw new Error('Simple fullscreen exit was rejected');
  await waitForFullscreen(false);
  if (!await windowApi.setSimpleFullscreen(false)) throw new Error('Repeated simple fullscreen exit was rejected');
  for (let attempt = 0; attempt < 120; attempt++) {
    const restored = await windowApi.getState();
    if (restored.width === normal.width && restored.height === normal.height) {
      await finish(null);
      return;
    }
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  throw new Error('Simple fullscreen did not restore windowed size');
}

try {
  if (mode.has('peer')) await checkPeer();
  else {
    await checkDisplayLookup();
    if (mode.has('lookup')) { await waitForPeer(); await finish(null); }
    else if (mode.has('simple')) await checkSimpleFullscreen();
    else await checkFullscreen();
  }
} catch (error) {
  await finish(String(error?.message ?? error));
}
'@
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$properties = @('-m:1', '-p:UseSharedCompilation=false', '-v:q')
if ($NativeAdapterDirectory) { $properties += "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)" }
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output @properties
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release @properties
}
$suffix = if ($RuntimeIdentifier) { if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } } elseif ($IsWindows) { '.exe' }
$exe = "$output/FullscreenMonitorProbe$suffix"
if ($BuildOnly) { $exe; return }
$arguments = @(
    if ($Simple) { '--simple' }
    if ($DisplayLookupOnly) { '--display-lookup-only' }
    if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" }
)
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75
