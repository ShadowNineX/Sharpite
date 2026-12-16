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
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add(args[0]);
    start.ArgumentList.Add("file with spaces");
    start.ArgumentList.Add("probe://open/12");
    using var secondary = Process.Start(start)!;
};
app.Activated += values => { Check.Activated = values.Length == 3 && values[1] == "file with spaces"; };
app.DeepLinkOpened += link => { Check.Link = link == "probe://open/12"; };
_ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ => app.Quit());
app.Run();
if (args.Length == 1) Environment.ExitCode = Check.Passed ? 0 : 1;
/// <summary>Exercise the generated desktop client via a second real launch.</summary>
public static class Check {
    internal static SharpiteApp Host = null!;
    internal static bool Activated, Link, Passed;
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
import {desktop, finish} from "./sharpite/bindings.js";
try {
  const values = await desktop.activation.getInitialArguments();
  // Subscribe after the child has had a chance to exit.
  await new Promise(resolve => setTimeout(resolve, 700));
  const later = new Promise(resolve => desktop.activation.onActivated(resolve));
  const link = new Promise(resolve => desktop.activation.onDeepLink(resolve));
  const forwarded = await later;
  await desktop.storage.clear("cache");
  await desktop.windowState.save();
  await desktop.windowState.reset();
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
  await finish(values.length === 1 && forwarded[1] === "file with spaces" && await link === "probe://open/12");
} catch (error) { console.error(error); await finish(false); }
</script></body></html>
'@
dotnet build $probe -c Release -m:1 -p:UseSharedCompilation=false -v:q
$suffix = if ($IsWindows) { '.exe' } else { '' }
& "$probe/bin/Release/net11.0/ActivationProbe$suffix" ([Guid]::NewGuid().ToString('N'))
exit $LASTEXITCODE
