#Requires -Version 7.3
param([switch] $Chromium, [switch] $NativeAot)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'This window state probe requires Windows with WebView2.' }

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$key = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/window-state-$key"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/WindowStateProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Security.Cryptography;
using System.Text;
using Sharpite;
using Sharpite.Samples;

var phase = args[0];
var key = Guid.ParseExact(args[1], "N").ToString("N");
var prefix = "org.sharpite.probe.windowstate." + key;
var builder = SharpiteApp.CreateBuilder(args).Identity(prefix, "Window state probe")
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .CaptureFrontendErrors().MainWindow(w => w.Profile("window-state").Size(460, 315)
        .PersistState(WindowStateParts.All)
        .AllowWindowDecorations()
        .AllowDesktop(DesktopAccess.Window | DesktopAccess.WindowState | DesktopAccess.Displays))
    .Window("secondary", w => w.Size(430, 310).PersistState(WindowStateParts.Size | WindowStateParts.Visible)
        .AllowDesktop(DesktopAccess.Window));
if (phase == "seed") builder.Window("unconfigured", w => w.Size(410, 290)
    .AllowDesktop(DesktopAccess.Window | DesktopAccess.WindowState));
using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 24, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: desktop window state " + phase);
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
Probe.App = app;
Probe.Phase = phase;
Probe.SummaryFile = Path.Combine(AppContext.BaseDirectory, key + ".normal");
Probe.PlacementDirectory = Path.Combine(app.Paths.LocalAppData!, "Sharpite",
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix)))[..32]);
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window => { if (window.Name == "main") smoke.Begin("native window state transitions"); };
app.Run();

/// <summary>Fixture control from the packaged frontend.</summary>
public static class Probe
{
    internal static SmokeTest Smoke = null!;
    internal static SharpiteApp App = null!;
    internal static string Phase = "";
    internal static string SummaryFile = "";
    internal static string PlacementDirectory = "";
    private static readonly TaskCompletionSource Denied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource Unconfigured = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets the fixture phase.</summary>
    [JsFunction] public static string GetPhase() => Phase;
    /// <summary>Stores an observed normal geometry.</summary>
    [JsFunction] public static void RecordNormal(string summary) => File.WriteAllText(SummaryFile, summary);
    /// <summary>Reads the recorded normal geometry.</summary>
    [JsFunction] public static string ReadNormal() => File.ReadAllText(SummaryFile);
    /// <summary>Reads the fixture's main window data.</summary>
    [JsFunction] public static string ReadSavedMain() => ReadWindow("main");
    /// <summary>Reads the fixture's secondary window data.</summary>
    [JsFunction] public static string ReadSavedSecondary() => ReadWindow("secondary");
    /// <summary>Reports that an unprivileged window was denied.</summary>
    [JsFunction] public static void ReportDenied() => Denied.TrySetResult();
    /// <summary>Reports that a granted window with no configured parts returned false.</summary>
    [JsFunction] public static void ReportUnconfigured() => Unconfigured.TrySetResult();
    /// <summary>Waits for both startup restore-boundary checks.</summary>
    [JsFunction] public static Task WaitForRestoreBoundary() =>
        Task.WhenAll(Denied.Task, Unconfigured.Task).WaitAsync(TimeSpan.FromSeconds(6));
    /// <summary>Sets the secondary size and then hides it on the UI thread.</summary>
    [JsFunction] public static async Task HideSecondary()
    {
        var secondary = App.GetWindow("secondary");
        secondary.SetSize(540, 360);
        await secondary.GetStateAsync();
        secondary.Hide();
        await secondary.SaveStateAsync();
    }
    /// <summary>Reads whether the secondary window reopened hidden at its remembered size.</summary>
    [JsFunction] public static async Task<bool> IsSecondaryRestored()
    {
        var state = await App.GetWindow("secondary").GetStateAsync();
        return !state.IsVisible && Math.Abs(state.Width - 540) <= 3 && Math.Abs(state.Height - 360) <= 3;
    }
    /// <summary>Reports a fixture outcome.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
    /// <summary>Writes a checkpoint to the fixture output.</summary>
    [JsFunction] public static void Checkpoint(string label) => Console.WriteLine(label);

    private static string ReadWindow(string name) => File.ReadAllText(Path.Combine(PlacementDirectory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..32] + ".json"));
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><head><title>Window state probe</title></head><body>Window state probe<script type="module">
import {desktop, getPhase, recordNormal, readNormal, readSavedMain, readSavedSecondary, hideSecondary,
  isSecondaryRestored, reportDenied, reportUnconfigured, waitForRestoreBoundary, finish, checkpoint} from './sharpite/bindings.js';
const win = desktop.window;
const state = desktop.windowState;
const near = (a,b) => Math.abs(a-b) <= 3;
const bounds = ({x,y,width,height}) => [x,y,width,height];
const matches = (window, expected) => bounds(window).every((value, i) => near(value, expected[i]));
const dressed = (window, enabled) => window.isDecorated === enabled &&
  document.documentElement.hasAttribute('data-sharpite-borderless') === !enabled;
const forbidden = action => action.then(() => false, error => error.message === 'forbidden');
async function reach(predicate, label) {
  let actual;
  for (let attempt = 0; attempt < 120; attempt++) {
    actual = await win.getState();
    if (predicate(actual)) return actual;
    await new Promise(resolve => setTimeout(resolve, 25));
  }
  throw new Error(`${label}: ${JSON.stringify(actual)}`);
}
const name = (await win.getState()).name;
const phase = await getPhase();
if (name === 'main') {
  try {
    if (phase === 'seed') {
      await waitForRestoreBoundary();
      await checkpoint('Verified restoration and decoration grants are independent of the window read grant.');
      await reach(actual => dressed(actual, true), 'initial native decorations');
      await win.setDecorations(false);
      await reach(actual => dressed(actual, false), 'borderless window and activated custom controls');
      const current = (await desktop.screen.getDisplays()).find(item => item.isCurrent);
      if (!current) throw new Error('Current display unavailable');
      const expected = [current.workArea.x + 91, current.workArea.y + 105, 640, 418];
      await win.setSize(expected[2], expected[3]);
      await win.setPosition(expected[0], expected[1]);
      const normal = bounds(await reach(actual => matches(actual, expected), 'seed bounds'));
      await recordNormal(JSON.stringify(normal));
      await state.save();
      await win.setFullscreen(true);
      await reach(actual => actual.isFullscreen, 'seed fullscreen');
      await win.setDecorations(true);
      await reach(actual => actual.isFullscreen && dressed(actual, true), 'native frame preference while fullscreen');
      await win.setDecorations(false);
      await reach(actual => actual.isFullscreen && dressed(actual, false), 'borderless preference while fullscreen');
      await hideSecondary();
      const secondary = JSON.parse(await readSavedSecondary());
      if (secondary.Visible !== false || !near(secondary.Width, 540) || !near(secondary.Height, 360) ||
          'Maximized' in secondary || 'Fullscreen' in secondary || 'X' in secondary || 'Y' in secondary || 'Decorated' in secondary)
        throw new Error(`Unexpected secondary persisted state ${JSON.stringify(secondary)}`);
      await win.hide();
      await reach(actual => !actual.isVisible && actual.isFullscreen, 'seed hidden fullscreen');
      await state.save();
      const saved = JSON.parse(await readSavedMain());
      if (saved.Visible !== false || saved.Fullscreen !== true || saved.Decorated !== false ||
          ![saved.X,saved.Y,saved.Width,saved.Height].every((value,i) => near(value, normal[i])))
        throw new Error(`Incorrect normal geometry in hidden fullscreen: ${JSON.stringify(saved)}`);
      await checkpoint('Verified visible/size-only JSON and preserved normal main geometry while hidden and fullscreen.');
    } else {
      const normal = JSON.parse(await readNormal());
      await reach(actual => actual.isVisible && actual.isFullscreen && dressed(actual, false), 'startup guard and persisted decorations');
      if (!await isSecondaryRestored()) throw new Error('Secondary did not reopen hidden at the saved size.');
      await win.setFullscreen(false);
      await reach(actual => !actual.isFullscreen && matches(actual, normal) && dressed(actual, false), 'startup normal geometry');
      await win.setDecorations(true);
      await reach(actual => dressed(actual, true), 'restored native frame and disabled custom controls');
      await win.setSize(520, 328);
      await win.setPosition(normal[0] + 85, normal[1] + 55);
      await reach(actual => !matches(actual, normal), 'displaced geometry');
      if (!await state.restore()) throw new Error('Generated windowState.restore() did not apply saved state.');
      await reach(actual => actual.isVisible && actual.isFullscreen && dressed(actual, false), 'manually restored fullscreen and frame preference');
      await win.setFullscreen(false);
      await reach(actual => !actual.isFullscreen && matches(actual, normal), 'manually restored normal geometry');
      await checkpoint('Verified main remained reachable, secondary reopened hidden, and generated restore recovered decorations, fullscreen and normal geometry.');
    }
    await finish(null);
  } catch (error) { await finish(String(error)); }
} else if (name === 'secondary' && phase === 'seed') {
  if (!await forbidden(state.restore()) || !await forbidden(win.setDecorations(false)))
    await finish('A window with only the window read/control grant obtained restore or decoration access.');
  else await reportDenied();
} else if (name === 'unconfigured') {
  if (await state.restore() !== false) await finish('Restore without configured parts did not return false.');
  else await reportUnconfigured();
}
</script></body></html>
'@

$properties = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($NativeAot) {
    $rid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    dotnet publish "$probe/WindowStateProbe.csproj" -c Release -m:1 -r $rid -p:PublishAot=true `
        -p:UseSharedCompilation=false -o "$probe/publish" -v:q @properties
    $exe = "$probe/publish/WindowStateProbe.exe"
} else {
    dotnet build "$probe/WindowStateProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @properties
    $exe = "$probe/bin/Release/net11.0/WindowStateProbe.exe"
}
$backend = @(if ($Chromium) { '--chromium' })
Invoke-SharpiteSmoke $exe (@('seed', $key) + $backend) -TimeoutSeconds 42
Invoke-SharpiteSmoke $exe (@('verify', $key) + $backend) -TimeoutSeconds 42
