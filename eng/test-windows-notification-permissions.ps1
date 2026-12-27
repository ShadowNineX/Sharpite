#Requires -Version 7.3
param([switch] $BuildOnly)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'Only run the notification permission probe on a disposable GitHub-hosted Windows desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/windows-notification-permissions-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'NotificationPermissionProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" ((@'
using Sharpite;
using Sharpite.Samples;

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.notificationpermissions.PROBE_ID", "Notification permission probe")
    .CaptureFrontendErrors()
    .MainWindow(w => w.AllowNotificationPermissionChecks())
    .Window("ordinary", w => w.Navigate("/?ordinary").AllowDesktop(DesktopAccess.Notifications))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: Windows notification permission routes match the managed status and require their own grant");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.Run();

/// <summary>Collects observations from two windows with independent notification grants.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static int completed;

    /// <summary>Compares both frontend permission routes with the managed Windows status.</summary>
    [JsFunction]
    public static async Task Finish(bool ordinary, string? permission, string? requested, string? error)
    {
        Smoke.Begin("both windows to report notification permission results");
        if (error is not null) { Smoke.Fail(error); return; }
        if (!ordinary)
        {
            var managed = (await App.Notifications.GetPermissionAsync()).ToString().ToLowerInvariant();
            if (managed is not ("allowed" or "denied" or "undetermined" or "unavailable" or "unsupported" or "failed") ||
                permission != managed || requested != managed)
            {
                Smoke.Fail($"Notification permission mismatch (get={permission}, request={requested}, managed={managed}).");
                return;
            }
            Console.WriteLine($"Notification permission status: {managed}");
        }
        int window = ordinary ? 2 : 1;
        if ((Interlocked.Or(ref completed, window) | window) == 3) Smoke.Pass();
    }
}
'@).Replace('PROBE_ID', $id))
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Notification permission probe</title>
<script type="module">
import { desktop, finish } from './sharpite/bindings.js';
const ordinary = location.search === '?ordinary';
const { getPermission, requestPermission, send } = desktop.notifications;

async function expectForbidden(action, route) {
  try { await action(); }
  catch (error) {
    if (error.message === 'forbidden') return;
    throw new Error(`${route} rejected with ${error.message}`);
  }
  throw new Error(`${route} unexpectedly succeeded`);
}

try {
  if (ordinary) {
    await expectForbidden(getPermission, 'getPermission');
    await expectForbidden(requestPermission, 'requestPermission');
    await finish(true, null, null, null);
  } else {
    const permission = await getPermission();
    const requested = await requestPermission();
    // A grant regression can never send a toast because the host requires text arguments.
    await expectForbidden(() => send(null, null), 'send');
    await finish(false, permission, requested, null);
  }
} catch (error) { await finish(ordinary, null, null, String(error)); }
</script>
'@

dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
$exe = "$probe/bin/Release/net11.0/NotificationPermissionProbe.exe"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe @('--no-tray')
