#Requires -Version 7.3
param([switch] $ExpectUnavailable, [switch] $RequireTray, [switch] $Chromium, [switch] $WestonXWayland)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/positioner-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/PositionerProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.positioner." + Guid.NewGuid().ToString("N"), "Positioner probe")
    .UseTray().CaptureFrontendErrors().MainWindow(w => w.Profile("positioner").Size(420, 300)
        .AllowDesktop(DesktopAccess.Window | DesktopAccess.Displays | DesktopAccess.AppInfo | DesktopAccess.Activation));
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 20, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: desktop window positioning probe");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("the placement checks");
app.Run();

/// <summary>Completes the native positioning smoke test.</summary>
public static class Probe
{
    internal static SmokeTest Smoke = null!;
    /// <summary>Reports the checks performed by the page.</summary>
    [JsFunction] public static void Checkpoint(string message) => Console.WriteLine(message);
    /// <summary>Reports success or a placement error.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Sharpite positioner probe<script type="module">
import {desktop, checkpoint, finish} from "./sharpite/bindings.js";
const win = desktop.window;
let shadow = 0;
async function reach(predicate, label) {
  for (let attempt = 0; attempt < 80; attempt++) {
    const state = await win.getState();
    state.x += shadow;
    state.y += shadow;
    if (predicate(state)) return state;
    await new Promise(resolve => setTimeout(resolve, 25));
  }
  throw new Error(`The desktop never reached ${label}: ${JSON.stringify(await win.getState())}`);
}
try {
  const args = await desktop.activation.getInitialArguments();
  const top = await win.place("topLeft");
  if (args.includes("--expect-unavailable")) {
    if (top || await win.place("tray")) throw new Error("Unavailable desktop placement was reported as accepted.");
    await checkpoint("OK: top-level placement returned unavailable");
  } else {
    if (!top) throw new Error("The desktop refused a work-area anchor.");
    const display = (await desktop.screen.getDisplays()).find(item => item.isCurrent);
    if (!display) throw new Error("No current display for the position probe.");
    const work = display.workArea;
    const os = (await desktop.app.getInfo()).platform;
    const scale = os === "windows" ? display.scalePercent / 100 : 1;
    // GTK's position on Weston XWayland includes the outer shadow, unlike its move request.
    if (args.includes("--weston-xwayland")) shadow = Math.floor(3200 / display.scalePercent);
    const near = (a, b, tolerance) => Math.abs(a - b) <= tolerance;
    const initial = await reach(w => near(w.x, work.x, 16 * scale) && near(w.y, work.y, 20 * scale), "top-left");
    if (!await win.place("bottomRight")) throw new Error("The desktop refused bottom-right placement.");
    const bottom = await reach(w => near(w.x, work.x + work.width - w.width * scale, 22 * scale) &&
      near(w.y, work.y + work.height - w.height * scale, os === "windows" ? 22 * scale : 45), "bottom-right");
    if (near(initial.x, bottom.x, 20) && near(initial.y, bottom.y, 20)) throw new Error("Placement did not move the frame.");
    if (!await win.place("center")) throw new Error("The desktop refused center placement.");
    await reach(w => near(w.x, work.x + (work.width - w.width * scale) / 2, 22 * scale) &&
      near(w.y, work.y + (work.height - w.height * scale) / 2, os === "windows" ? 22 * scale : 45), "center");
    await checkpoint("OK: top-left, bottom-right and center work-area anchors");
    const anchored = await win.place("tray");
    if (args.includes("--require-tray") && !anchored) throw new Error("The configured tray geometry was unavailable.");
    if (anchored) {
      const position = await reach(w => !near(w.x, work.x + (work.width - w.width * scale) / 2, 20) ||
        !near(w.y, work.y + (work.height - w.height * scale) / 2, 35), "tray-relative placement");
      const trayDisplay = (await desktop.screen.getDisplays()).find(item => item.isCurrent);
      const bounds = trayDisplay.workArea;
      const trayScale = os === "windows" ? trayDisplay.scalePercent / 100 : 1;
      if (position.x < bounds.x - 16 * trayScale || position.y < bounds.y - 20 * trayScale ||
          position.x + position.width * trayScale > bounds.x + bounds.width + 22 * trayScale ||
          position.y + position.height * trayScale > bounds.y + bounds.height + 22 * trayScale)
        throw new Error("Constrained tray placement extended beyond the work area.");
      await checkpoint("OK: tray-relative placement");
    } else await checkpoint("OK: no tray geometry available on this desktop");
  }
  await finish(null);
} catch (error) { await finish(String(error)); }
</script></body></html>
'@

$buildOptions = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build "$probe/PositionerProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @buildOptions
$suffix = if ($IsWindows) { '.exe' } else { '' }
$options = @(
    if ($Chromium) { '--chromium' }
    if ($RequireTray) { '--require-tray' }
    if ($WestonXWayland) { '--weston-xwayland' }
    if ($ExpectUnavailable -or ($IsLinux -and ($env:GDK_BACKEND -eq 'wayland' -or ($env:WAYLAND_DISPLAY -and !$env:DISPLAY)))) {
        '--expect-unavailable'
    }
)
Invoke-SharpiteSmoke "$probe/bin/Release/net11.0/PositionerProbe$suffix" $options
