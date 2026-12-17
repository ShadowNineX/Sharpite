#Requires -Version 7.3
# Exercise real apphost activation and delayed JS subscriptions using an isolated profile.
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$probe = Join-Path "$PSScriptRoot/.." ('artifacts/activation-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$PSScriptRoot/../samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/ActivationProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Sharpite;
using System.Diagnostics;
var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe." + args[0], "Activation probe")
    .UseSingleInstance().DeepLink("probe")
    .MainWindow(w => w.Profile("probe").AllowDesktop(DesktopAccess.Activation | DesktopAccess.Taskbar |
        DesktopAccess.AppInfo | DesktopAccess.WebViewData | DesktopAccess.WindowState | DesktopAccess.Theme));
using var app = builder.Build();
Check.Host = app;
app.Error += error => Console.WriteLine(error.Message);
app.WindowReady += w => {
    if (args.Length != 1) throw new InvalidOperationException("The secondary launch opened another window.");
    Check.Stage("primary window ready");
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add(args[0]);
    start.ArgumentList.Add("file with spaces");
    start.ArgumentList.Add("probe://open/12");
    var secondary = Process.Start(start)!;
    _ = ObserveExitAsync(secondary);
};
app.Activated += values => { Check.Activated = values.Length == 3 && values[1] == "file with spaces"; };
app.DeepLinkOpened += link => { Check.Link = link == "probe://open/12"; };
// A fresh runner can spend much of the first launch creating a WebView2 profile.
using var watchdog = new CancellationTokenSource();
_ = WatchAsync(watchdog.Token);
app.Run();
watchdog.Cancel();
if (args.Length == 1) Environment.ExitCode = Check.Passed ? 0 : 1;

static async Task ObserveExitAsync(Process child)
{
    using (child)
    {
        await child.WaitForExitAsync();
        Console.WriteLine($"Activation secondary exited with {child.ExitCode}.");
    }
}

async Task WatchAsync(CancellationToken token)
{
    try { await Task.Delay(TimeSpan.FromSeconds(60), token); }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
    Console.Error.WriteLine($"Activation timeout after {Check.LastStage}. Arguments={Check.Activated}, deep link={Check.Link}.");
    app.Quit();
}

/// <summary>Exercise the generated desktop client via a second real launch.</summary>
public static class Check {
    internal static SharpiteApp Host = null!;
    internal static volatile bool Activated, Link, Passed;
    internal static volatile string LastStage = "starting the desktop host";
    /// <summary>Report an integration checkpoint without logging user arguments.</summary>
    [JsFunction] public static void Stage(string name) {
        LastStage = name;
        Console.WriteLine($"Activation probe: {name}");
    }
    /// <summary>Return the frontend result to the primary process.</summary>
    [JsFunction] public static void Finish(bool ok) {
        Passed = ok && Activated && Link;
        Console.WriteLine($"Activation: JS={ok} arguments={Activated} link={Link}");
        Host.Quit();
    }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Sharpite activation probe<script type="module">
import {desktop, finish, stage} from "./sharpite/bindings.js";
try {
  const values = await desktop.activation.getInitialArguments();
  await stage("initial arguments received");
  // Subscribe after the child has had a chance to exit.
  await new Promise(resolve => setTimeout(resolve, 700));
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
& "$probe/bin/Release/net11.0/ActivationProbe$suffix" ([Guid]::NewGuid().ToString('N'))
exit $LASTEXITCODE
