#Requires -Version 7.3
param([switch] $BuildOnly, [string] $RuntimeIdentifier)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/caption-buttons-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'CaptionButtonsProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

const string runtimeArgument = "--expect-rid=";
var expectedRuntime = args.FirstOrDefault(value => value.StartsWith(runtimeArgument, StringComparison.Ordinal))?[runtimeArgument.Length..];
if (expectedRuntime is not null && RuntimeInformation.RuntimeIdentifier != expectedRuntime)
    throw new PlatformNotSupportedException($"Expected {expectedRuntime}, got {RuntimeInformation.RuntimeIdentifier}.");

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.caption." + Guid.NewGuid().ToString("N"), "Caption button probe")
    .CaptureFrontendErrors()
    .MainWindow(w => w.AllowDesktop(DesktopAccess.Window).AllowWindowDecorations()
        .AllowWindowCaptionButtonChanges().AllowWindowEnabledChanges())
    .Window("peer", w => w.Navigate("/?peer").AllowDesktop(DesktopAccess.Window))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: native caption policy, window-local grant and programmatic close");
        Console.WriteLine("PASS: native window input policy, restoration and peer isolation");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("caption changes and peer permission");
app.Run();

/// <summary>Exposes the applicable native controls and checks managed close.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static readonly TaskCompletionSource peer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Reports whether the desktop supports all three caption controls.</summary>
    [JsFunction]
    public static bool AllCaptionButtons() => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>Records a denied request from a window without the caption grant.</summary>
    [JsFunction]
    public static void PeerDenied() => peer.TrySetResult();

    /// <summary>Waits for the separate peer's denial.</summary>
    [JsFunction]
    public static Task WaitForPeer() => peer.Task.WaitAsync(TimeSpan.FromSeconds(15));

    /// <summary>Reads whether the separate peer remains enabled in the native host.</summary>
    [JsFunction]
    public static Task<bool?> PeerInputEnabled() => App.GetWindow("peer").GetInputEnabledAsync();

    /// <summary>Checks that the managed app still controls the window lifetime.</summary>
    [JsFunction]
    public static void CloseMain() => App.Dispatch(() =>
    {
        var window = App.MainWindow;
        window.Closed += Smoke.Pass;
        window.Close();
    });

    /// <summary>Reports a frontend assertion failure.</summary>
    [JsFunction]
    public static void Failed(string message) => Smoke.Fail(message);
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Caption button probe</title><script type="module" src="./check.js"></script>'
Set-Content "$probe/frontend/check.js" @'
import { allCaptionButtons, closeMain, desktop, failed, peerDenied, peerInputEnabled, waitForPeer } from '/sharpite/bindings.js';
const api = desktop.window;
const check = (condition, message) => { if (!condition) throw new Error(message); };
try {
  if (location.search === '?peer') {
    let denied = false;
    try { await api.setClosable(false); }
    catch (error) { denied = String(error).includes('forbidden'); }
    check(denied, 'A window without the grant changed its caption button.');
    denied = await api.setInputEnabled(false).then(() => false, error => String(error).includes('forbidden'));
    check(denied, 'A window without the grant changed its input state.');
    await peerDenied();
  } else {
    await waitForPeer();
    check(await api.getInputEnabled() === true, 'Expected window input to be enabled.');
    check(await api.setInputEnabled(false) && await api.getInputEnabled() === false, 'Could not disable window input.');
    check(await api.setInputEnabled(false), 'Disabling input twice should succeed.');
    check(await peerInputEnabled() === true, 'Disabling input also disabled a peer.');
    check(await api.setInputEnabled(true) && await api.getInputEnabled() === true, 'Could not restore window input.');
    const all = await allCaptionButtons();
    const controls = [[api.getClosable, api.setClosable]];
    if (all) controls.push([api.getMinimizable, api.setMinimizable], [api.getMaximizable, api.setMaximizable]);
    else {
      check(await api.getMinimizable() === null && await api.getMaximizable() === null, 'GTK reported unsupported caption buttons.');
    }
    for (const [get, set] of controls) {
      check(await get() === true, 'Expected the default caption control to be enabled.');
      check(await set(false) && await get() === false, 'Could not disable the caption control.');
    }
    await api.setDecorations(false);
    await api.setDecorations(true);
    await api.setResizable(false);
    await api.setResizable(true);
    for (const [get, set] of controls) {
      check(await get() === false, 'Frame changes lost the caption control policy.');
      check(await set(true) && await get() === true, 'Could not restore the caption control.');
    }
    check(await api.setClosable(false), 'Could not disable close before managed teardown.');
    await closeMain();
  }
} catch (error) {
  await failed(String(error?.stack ?? error));
}
'@

if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$suffix = if ($RuntimeIdentifier) { if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } } elseif ($IsWindows) { '.exe' }
$exe = "$output/CaptionButtonsProbe$suffix"
if ($BuildOnly) { $exe; return }
$arguments = @(if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" })
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 80
