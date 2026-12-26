#Requires -Version 7.3
# Exercise web content permission overrides without showing a notification or accessing a device.
param([switch] $BuildOnly)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Only run on a disposable GitHub-hosted Windows desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/permissions-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/PermissionProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.permissions." + Guid.NewGuid().ToString("N"), "Browser permission probe")
    .MainWindow(w => w.Profile("same").SetWebViewPermission(WebViewPermission.Notifications, WebViewPermissionDecision.Deny))
    .Window("peer", w => w.Navigate("/?peer").Profile("same")
        .SetWebViewPermission(WebViewPermission.Notifications, WebViewPermissionDecision.Allow))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: WebView2 allowed and denied browser notification requests without displaying notifications");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
smoke.Begin("two opposite browser permission decisions");
app.Error += error => smoke.Fail(error.Message);
app.Run();

/// <summary>Track each document's decisions, including a second request after reload.</summary>
public static class Probe
{
    internal static SmokeTest Smoke = null!;
    private static int completed;
    /// <summary>Require the configured browser decision in each document.</summary>
    [JsFunction] public static void Check(bool peer, bool reloaded, string state)
    {
        if (state != (peer ? "granted" : "denied"))
        {
            Smoke.Fail($"Unexpected permission decision {state} (peer={peer}, reload={reloaded}).");
            return;
        }
        var bit = (peer ? 2 : 1) << (reloaded ? 2 : 0);
        if ((Interlocked.Or(ref completed, bit) | bit) == 15) Smoke.Pass();
    }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Browser permission check</title>
<script type="module">
import {check} from './sharpite/bindings.js';
const peer = location.search === '?peer';
const reloaded = sessionStorage.getItem('phase') === 'repeat';
try {
  const state = await Notification.requestPermission();
  await check(peer, reloaded, state);
  if (!reloaded) {
    sessionStorage.setItem('phase', 'repeat');
    location.reload();
  }
} catch (error) {
  await check(peer, reloaded, error.name);
}
</script>
'@
dotnet build "$probe/PermissionProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q
if ($BuildOnly) { return }
Invoke-SharpiteSmoke "$probe/bin/Release/net11.0/PermissionProbe.exe" @() -TimeoutSeconds 75
