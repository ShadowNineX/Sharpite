#Requires -Version 7.3
param([switch] $Chromium, [switch] $NativeAot)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -and !$IsLinux -and !$IsMacOS) { throw 'This window state probe requires a desktop host.' }
if (!$IsWindows -and $Chromium) { throw 'The portable window state probe uses the system webview.' }

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$key = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/window-state-$key"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/WindowStateProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Sharpite;
using Sharpite.Samples;

var phase = args[0];
var key = Guid.ParseExact(args[1], "N").ToString("N");
var prefix = "org.sharpite.probe.windowstate." + key;
var builder = SharpiteApp.CreateBuilder(args).Identity(prefix, "Window state probe")
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .CaptureFrontendErrors().MainWindow(w => w.Navigate("/?fixture=main").Profile("window-state").Size(460, 315)
        .PersistState(WindowStateParts.All)
        .AllowWindowDecorations()
        .AllowDesktop(DesktopAccess.Window | DesktopAccess.WindowState | DesktopAccess.Displays))
    .Window("secondary", w => w.Navigate("/?fixture=secondary").Size(430, 310).PersistState(WindowStateParts.Size | WindowStateParts.Visible)
        .AllowDesktop(DesktopAccess.Window))
    .Window("manual", w => w.Navigate("/?fixture=manual").Size(390, 300).ConfigureStatePersistence(WindowStateParts.Size | WindowStateParts.Visible,
        restoreOnStartup: false, saveOnClose: false).AllowDesktop(DesktopAccess.Window));
if (phase == "seed") builder.Window("unconfigured", w => w.Navigate("/?fixture=unconfigured").Size(410, 290)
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
app.Error += error => smoke.Fail($"Window state {phase}, {error.WindowName ?? "host"} {error.Source}: {error.Message}");
app.DocumentTitleChanged += (window, title) =>
{
    if (title == $"Window state fixture {window.Name}")
        Console.WriteLine($"Window state {phase}, {window.Name}: startup document title observed");
};
app.WindowReady += window => Probe.ObserveStartup(window.Name, "native ready");
Console.WriteLine($"Window state probe starting {phase}");
Probe.CheckStartup();
app.Run();

/// <summary>Fixture control from the packaged frontend.</summary>
public static class Probe
{
    internal static SmokeTest Smoke = null!;
    internal static SharpiteApp App = null!;
    internal static string Phase = "";
    internal static string SummaryFile = "";
    internal static string PlacementDirectory = "";
    private static readonly string[] SeedWindows = ["main", "secondary", "manual", "unconfigured"];
    private static readonly string[] MainWindow = ["main"];
    private static readonly ConcurrentDictionary<(string Window, string Milestone), byte> StartupMilestones = new();
    private static readonly TaskCompletionSource Startup = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets the fixture phase.</summary>
    [JsFunction] public static string GetPhase() => Phase;
    /// <summary>Whether to use compositor-independent checks.</summary>
    [JsFunction] public static bool IsPortable() => !OperatingSystem.IsWindows();
    /// <summary>Stores an observed normal geometry.</summary>
    [JsFunction] public static void RecordNormal(string summary) => File.WriteAllText(SummaryFile, summary);
    /// <summary>Reads the recorded normal geometry.</summary>
    [JsFunction] public static string ReadNormal() => File.ReadAllText(SummaryFile);
    /// <summary>Reads the fixture's main window data.</summary>
    [JsFunction] public static string ReadSavedMain() => ReadWindow("main");
    /// <summary>Reads the fixture's secondary window data.</summary>
    [JsFunction] public static string ReadSavedSecondary() => ReadWindow("secondary");
    /// <summary>Reads the manually managed window's saved data.</summary>
    [JsFunction] public static string ReadSavedManual() => ReadWindow("manual");
    /// <summary>Reports that the named page started its generated bridge calls.</summary>
    [JsFunction] public static void FrontendStarted(string name) => ObserveStartup(name, "frontend started");
    /// <summary>Reports that an unprivileged window was denied.</summary>
    [JsFunction] public static void ReportDenied() => ObserveStartup("secondary", "restore denied");
    /// <summary>Reports that a granted window with no configured parts returned false.</summary>
    [JsFunction] public static void ReportUnconfigured() => ObserveStartup("unconfigured", "nothing to restore");
    /// <summary>Waits for the native and frontend stages required by this phase.</summary>
    [JsFunction] public static Task WaitForStartup(CancellationToken cancellationToken) =>
        Startup.Task.WaitAsync(cancellationToken);

    internal static void ObserveStartup(string window, string milestone)
    {
        if (!StartupMilestones.TryAdd((window, milestone), 0)) return;
        Console.WriteLine($"Window state {Phase}, {window}: {milestone}");
        CheckStartup();
    }

    internal static void CheckStartup()
    {
        var windows = Phase == "seed" ? SeedWindows : MainWindow;
        var required = windows.SelectMany(window => new[] { (window, "native ready"), (window, "frontend started") });
        if (Phase == "seed")
            required = required.Concat([("secondary", "restore denied"), ("unconfigured", "nothing to restore")]);
        var pending = required.Where(milestone => !StartupMilestones.ContainsKey(milestone))
            .Select(milestone => $"{milestone.Item1}: {milestone.Item2}").ToArray();
        if (pending.Length != 0)
        {
            Smoke.PageLoaded($"{Phase} startup ({string.Join(", ", pending)})");
            return;
        }

        if (Smoke.Begin($"{Phase} native window state transitions")) Startup.TrySetResult();
    }
    /// <summary>Sets the secondary size and then hides it on the UI thread.</summary>
    [JsFunction] public static async Task HideSecondary()
    {
        var secondary = App.GetWindow("secondary");
        var manual = App.GetWindow("manual");
        secondary.SetSize(540, 360);
        await WaitWindow(secondary, state => Math.Abs(state.Width - 540) <= 3 && Math.Abs(state.Height - 360) <= 3);
        secondary.Hide();
        manual.SetSize(505, 330);
        await WaitWindow(manual, state => Math.Abs(state.Width - 505) <= 3 && Math.Abs(state.Height - 330) <= 3);
        manual.Hide();
        await WaitWindow(secondary, state => !state.IsVisible);
        await WaitWindow(manual, state => !state.IsVisible);
        var results = await App.SaveWindowStatesAsync(new WindowStateBatchOptions
            { Names = ["secondary", "manual", "unconfigured"], Parts = WindowStateParts.Size | WindowStateParts.Visible });
        if (results.Count != 2 || !results.GetValueOrDefault("secondary") || !results.GetValueOrDefault("manual") ||
            results.ContainsKey("unconfigured")) throw new InvalidOperationException("Batch save selection failed.");
        var unconfiguredFile = Path.Combine(PlacementDirectory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("unconfigured")))[..32] + ".json");
        if (File.Exists(unconfiguredFile)) throw new InvalidOperationException("Batch save wrote an unconfigured window.");
    }
    /// <summary>Reads whether the secondary window reopened hidden at its remembered size.</summary>
    [JsFunction] public static async Task<bool> IsSecondaryRestored()
    {
        var state = await WaitWindow(App.GetWindow("secondary"), state => !state.IsVisible &&
            Math.Abs(state.Width - 540) <= 3 && Math.Abs(state.Height - 360) <= 3);
        return !state.IsVisible && Math.Abs(state.Width - 540) <= 3 && Math.Abs(state.Height - 360) <= 3;
    }
    /// <summary>Restores the manually configured window through the batch API.</summary>
    [JsFunction] public static async Task<bool> RestoreManual()
    {
        var manual = App.GetWindow("manual");
        var initial = await manual.GetStateAsync();
        if (!initial.IsVisible || Math.Abs(initial.Width - 390) > 3) return false;
        var result = await App.RestoreWindowStatesAsync(new WindowStateBatchOptions { Names = ["manual", "unconfigured"] });
        var restored = await WaitWindow(manual, state => !state.IsVisible &&
            Math.Abs(state.Width - 505) <= 3 && Math.Abs(state.Height - 330) <= 3);
        bool ok = result.Count == 1 && result.GetValueOrDefault("manual") && !restored.IsVisible &&
            Math.Abs(restored.Width - 505) <= 3 && Math.Abs(restored.Height - 330) <= 3;
        // Change the live state after restoring. The next launch must still see
        // the earlier saved state because automatic close-time saving is off.
        manual.Show();
        manual.SetSize(465, 310);
        var changed = await WaitWindow(manual, state => state.IsVisible && Math.Abs(state.Width - 465) <= 3);
        return ok && changed.IsVisible && Math.Abs(changed.Width - 465) <= 3;
    }
    private static async Task<WindowState> WaitWindow(Window window, Func<WindowState, bool> predicate)
    {
        for (int attempt = 0; attempt < 120; attempt++)
        {
            var state = await window.GetStateAsync();
            if (predicate(state)) return state;
            await Task.Delay(25);
        }
        throw new TimeoutException("The desktop did not apply the requested window state.");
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
<!DOCTYPE html><html><head><title>Window state probe</title><script>
document.title = 'Window state fixture ' + new URLSearchParams(location.search).get('fixture');
</script></head><body>Window state probe<script type="module">
import {desktop, getPhase, isPortable, recordNormal, readNormal, readSavedMain, readSavedSecondary, readSavedManual, hideSecondary,
  isSecondaryRestored, restoreManual, reportDenied, reportUnconfigured, frontendStarted, waitForStartup,
  finish, checkpoint} from './sharpite/bindings.js';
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
async function run() {
  const name = new URLSearchParams(location.search).get('fixture');
  if (!name) throw new Error('Missing fixture window in the startup URL.');
  await frontendStarted(name);
  if ((await win.getState()).name !== name) throw new Error('Fixture page does not match its window.');
  const phase = await getPhase();
  if (name === 'secondary' && phase === 'seed') {
    if (!await forbidden(state.restore()) || !await forbidden(win.setDecorations(false)))
      throw new Error('A window with only the window read/control grant obtained restore or decoration access.');
    await reportDenied();
  } else if (name === 'unconfigured') {
    if (await state.restore() !== false) throw new Error('Restore without configured parts did not return false.');
    await reportUnconfigured();
  } else if (name === 'main') {
    await waitForStartup();
    await verifyMain(phase);
  }
}

async function verifyMain(phase) {
  try {
    if (phase === 'manual-check') {
      const saved = JSON.parse(await readSavedManual());
      if (saved.Visible !== false || !near(saved.Width, 505) || !near(saved.Height, 330))
        throw new Error(`Manual window was saved on close: ${JSON.stringify(saved)}`);
      await checkpoint('Verified manual window changes were not saved on close.');
    } else if (await isPortable()) {
      if (phase === 'seed') {
        await hideSecondary();
        await checkpoint('Verified filtered batch save and skipped unconfigured window.');
      } else {
        if (!await isSecondaryRestored()) throw new Error('Secondary did not restore its saved size and visibility.');
        if (!await restoreManual()) throw new Error('Manual batch restore failed.');
        await checkpoint('Verified startup and manual batch restoration.');
      }
    } else if (phase === 'seed') {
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
      if (!await restoreManual()) throw new Error('Manual batch restore did not recover the selected window.');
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
}
run().catch(error => finish(String(error)));
</script></body></html>
'@

$properties = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($NativeAot) {
    $rid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    dotnet publish "$probe/WindowStateProbe.csproj" -c Release -m:1 -r $rid -p:PublishAot=true `
        -p:UseSharedCompilation=false -o "$probe/publish" -v:q @properties
    $exe = "$probe/publish/WindowStateProbe$(if ($IsWindows) { '.exe' })"
} else {
    dotnet build "$probe/WindowStateProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @properties
    $exe = "$probe/bin/Release/net11.0/WindowStateProbe$(if ($IsWindows) { '.exe' })"
}
$backend = @(if ($Chromium) { '--chromium' })
Invoke-SharpiteSmoke $exe (@('seed', $key) + $backend) -TimeoutSeconds 60
Invoke-SharpiteSmoke $exe (@('verify', $key) + $backend) -TimeoutSeconds 60
Invoke-SharpiteSmoke $exe (@('manual-check', $key) + $backend) -TimeoutSeconds 60
