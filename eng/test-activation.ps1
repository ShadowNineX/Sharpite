#Requires -Version 7.3
# Exercise real apphost activation and delayed JS subscriptions using an isolated profile.
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
. "$PSScriptRoot/smoke.ps1"
$probe = Join-Path "$PSScriptRoot/.." ('artifacts/activation-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$PSScriptRoot/../samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/ActivationProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;
using System.Diagnostics;
var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe." + args[0], "Activation probe")
    .UseSingleInstance().DeepLink("probe")
    .MainWindow(w => w.Profile("probe").AllowDesktop(DesktopAccess.Activation | DesktopAccess.Taskbar |
        DesktopAccess.AppInfo | DesktopAccess.WebViewData | DesktopAccess.WindowState | DesktopAccess.Theme));
using var app = builder.Build();
if (args.Length != 1)
{
    app.WindowReady += _ => throw new InvalidOperationException("The secondary launch opened another window.");
    app.Run();
    return;
}
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: delayed subscribers received activation and deep link after secondary exit");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine($"Activation failed after {Check.LastStage}: {error}");
    app.Quit();
});
Check.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += w => {
    if (!smoke.Begin("the secondary launch to forward arguments, send a deep link and exit")) return;
    Check.Stage("primary window ready");
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add(args[0]);
    start.ArgumentList.Add("file with spaces");
    start.ArgumentList.Add("probe://open/12");
    var secondary = Process.Start(start)!;
    _ = ObserveExitAsync(secondary);
};
app.Activated += values => { Check.Activated = values.Length == 3 && values[1] == "file with spaces"; };
app.DeepLinkOpened += link => {
    if (link == "probe://open/12") Check.Link.TrySetResult();
    else smoke.Fail("Unexpected deep link.");
};
app.Run();

static async Task ObserveExitAsync(Process child)
{
    using (child)
    {
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            if (child.ExitCode != 0) Check.Smoke.Fail($"Secondary exited with code {child.ExitCode}.");
            else Check.Exited.TrySetResult();
        }
        catch (TimeoutException)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            Check.Smoke.Fail("The secondary app did not exit.");
        }
    }
}

/// <summary>Exercise the generated desktop client via a second real launch.</summary>
public static class Check {
    internal static SmokeTest Smoke = null!;
    internal static volatile bool Activated;
    internal static readonly TaskCompletionSource Link = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static volatile string LastStage = "starting the desktop host";
    /// <summary>Subscribe only after the native host has received the link and the sender has exited.</summary>
    [JsFunction] public static async Task WaitForForwarding(CancellationToken cancellationToken) {
        await Task.WhenAll(Link.Task, Exited.Task).WaitAsync(cancellationToken);
        Smoke.WaitingFor("the delayed frontend subscriptions and desktop checks");
    }
    /// <summary>Report an integration checkpoint without logging user arguments.</summary>
    [JsFunction] public static void Stage(string name) {
        LastStage = name;
        Console.WriteLine($"Activation probe: {name}");
    }
    /// <summary>Return the frontend result to the primary process.</summary>
    [JsFunction] public static void Finish(bool ok) {
        if (ok && Activated && Link.Task.IsCompletedSuccessfully && Exited.Task.IsCompletedSuccessfully) Smoke.Pass();
        else Smoke.Fail($"JS={ok}, arguments={Activated}, link={Link.Task.IsCompletedSuccessfully}, exited={Exited.Task.IsCompletedSuccessfully}");
    }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Sharpite activation probe<script type="module">
import {desktop, finish, stage, waitForForwarding} from "./sharpite/bindings.js";
try {
  const values = await desktop.activation.getInitialArguments();
  await stage("initial arguments received");
  await waitForForwarding();
  const later = new Promise(resolve => desktop.activation.onActivated(resolve));
  const link = new Promise(resolve => desktop.activation.onDeepLink(resolve));
  await stage("activation listeners attached");
  const [forwarded, deepLink] = await Promise.all([later, link]);
  await stage("arguments and deep link received");
  await desktop.storage.clear("cache");
  await stage("browser cache cleared");
  await desktop.windowState.save();
  await desktop.windowState.reset();
  await stage("window placement reset");
  if ((await desktop.app.getInfo()).platform === "windows") {
    try {
      await desktop.taskbar.setProgress(50);
      await desktop.taskbar.setProgress(-1);
      await desktop.taskbar.setBadge("2");
      await desktop.taskbar.setBadge("");
    } catch (error) {
      // A runner can lack a taskbar or Explorer session.
      if (error.message !== "desktop_unavailable") throw error;
    }
  }
  await finish(values.length === 1 && forwarded[1] === "file with spaces" && deepLink === "probe://open/12");
} catch (error) { console.error(error); await finish(false); }
</script></body></html>
'@
dotnet build $probe -c Release -m:1 -p:UseSharedCompilation=false -v:q
$suffix = if ($IsWindows) { '.exe' } else { '' }
Invoke-SharpiteSmoke "$probe/bin/Release/net11.0/ActivationProbe$suffix" @([Guid]::NewGuid().ToString('N'))
