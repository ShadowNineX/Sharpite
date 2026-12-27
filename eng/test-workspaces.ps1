#Requires -Version 7.3
param([switch] $Chromium)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/workspaces-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/WorkspaceProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.workspaces." + Guid.NewGuid().ToString("N"), "Workspace probe")
    .MainWindow(w => w.AllowWindowWorkspaceChanges().AllowWindowTaskbarChanges())
    .Window("peer", w => w.Navigate("/?peer").AllowDesktop(DesktopAccess.Window));
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 35, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: workspace visibility requests and separate per-window permission");
        Console.WriteLine("PASS: taskbar visibility requests and separate per-window permission");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.Run();

/// <summary>Qualifies the workspace opt-in without switching the user's workspace.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static int completed;

    /// <summary>Compare the page and host results with the selected platform.</summary>
    [JsFunction] public static async Task Finish(bool peer, bool allowed, bool reverted, bool skipped, bool shown, string? error)
    {
        Smoke.Begin("both workspace requests");
        if (error is not null) { Smoke.Fail(error); return; }
        bool? supported = OperatingSystem.IsMacOS() ? true :
            OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GDK_BACKEND") == "wayland" ? false : null;
        if (peer ? allowed || reverted : allowed != reverted || supported is { } expected && allowed != expected)
        {
            Smoke.Fail($"Unexpected workspace result (peer={peer}, enabled={allowed}, restored={reverted}).");
            return;
        }
        if (!peer && await App.MainWindow.SetVisibleOnAllWorkspacesAsync(false) != allowed)
        {
            Smoke.Fail("Host workspace request returned an unexpected result.");
            return;
        }
        bool? supportsTaskbar = OperatingSystem.IsWindows() ? true :
            OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("GDK_BACKEND") == "wayland" ? false : null;
        if (peer ? skipped || shown : skipped != shown || supportsTaskbar is { } taskbarExpected && skipped != taskbarExpected)
        {
            Smoke.Fail($"Unexpected taskbar result (peer={peer}, skipped={skipped}, restored={shown}).");
            return;
        }
        if (!peer && await App.MainWindow.SetTaskbarVisibleAsync(true) != shown)
        {
            Smoke.Fail("Host taskbar request returned an unexpected result.");
            return;
        }
        var flag = peer ? 2 : 1;
        if ((Interlocked.Or(ref completed, flag) | flag) == 3) Smoke.Pass();
    }
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Workspace probe</title><script type="module" src="./verify.js"></script>'
Set-Content "$probe/frontend/verify.js" @'
import { desktop, finish } from './sharpite/bindings.js';
const peer = location.search === '?peer';
try {
    if (peer) {
        const denied = await desktop.window.setVisibleOnAllWorkspaces(true)
            .then(() => false, error => error.message === 'forbidden');
        const deniedTaskbar = await desktop.window.setTaskbarVisible(false)
            .then(() => false, error => error.message === 'forbidden');
        await finish(true, !denied, false, !deniedTaskbar, false, null);
    } else {
        const enabled = await desktop.window.setVisibleOnAllWorkspaces(true);
        const restored = await desktop.window.setVisibleOnAllWorkspaces(false);
        const skipped = await desktop.window.setTaskbarVisible(false);
        const shown = await desktop.window.setTaskbarVisible(true);
        await finish(false, enabled, restored, skipped, shown, null);
    }
} catch (error) { await finish(peer, false, false, false, false, String(error)); }
'@
$options = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build "$probe/WorkspaceProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @options
$suffix = if ($IsWindows) { '.exe' } else { '' }
$arguments = @(if ($Chromium) { '--chromium' })
Invoke-SharpiteSmoke "$probe/bin/Release/net11.0/WorkspaceProbe$suffix" $arguments
