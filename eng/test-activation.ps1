#Requires -Version 7.3
# Exercise real apphost activation and delayed JS subscriptions using an isolated profile.
param([switch] $Chromium, [switch] $WebView2SingleSignOn)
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
    .UseSingleInstance().DeepLink("probe").HandleFileExtension("spdoc")
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .MainWindow(w => w.Profile("probe").AllowDesktop(DesktopAccess.Activation | DesktopAccess.Taskbar |
        DesktopAccess.AppInfo | DesktopAccess.WebViewData | DesktopAccess.WindowState | DesktopAccess.Theme | DesktopAccess.HostName));
if (args.Contains("--webview2-sso")) builder.UseWebView2SingleSignOn();
using var app = builder.Build();
if (args.Contains("--forward"))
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
        Console.WriteLine("PASS: initial and forwarded documents, deep links, and delayed activation subscribers");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine($"Activation failed after {Check.LastStage}: {error}");
    app.Quit();
});
Check.Smoke = smoke;
Check.WarmPath = Path.Combine(Path.GetDirectoryName(args[1])!, "Warm open #2.spdoc");
File.WriteAllText(Check.WarmPath, "Fixture document");
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += async w => {
    if (!smoke.Begin("the secondary launch to forward arguments, send a deep link and exit")) return;
    Check.Stage("primary window ready");
    if (OperatingSystem.IsWindows())
    {
        try
        {
            // Read only. The temporary app does not provision an AUMID.
            var center = app.Notifications;
            var state = await center.GetPermissionAsync();
            if (state is not (DesktopNotificationStatus.Allowed or DesktopNotificationStatus.Denied or DesktopNotificationStatus.Unavailable))
                throw new InvalidOperationException($"Unexpected WinRT notification status: {state}");
            if (await center.RegisterCategoryAsync("sample", new NotificationAction("view", "View")) != DesktopNotificationStatus.Accepted ||
                await center.RegisterCategoryAsync("reject", new NotificationAction("delete", "Delete", IsDestructive: true)) != DesktopNotificationStatus.Unsupported ||
                await center.UnregisterCategoryAsync("sample") != DesktopNotificationStatus.Accepted)
                throw new InvalidOperationException("Unexpected notification category support.");
            Console.WriteLine($"PASS: WinRT notification settings ({state}) and category checks without sending a toast");
        }
        catch (Exception ex) { smoke.Fail(ex.ToString()); return; }
    }
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add(args[0]);
    start.ArgumentList.Add("file with spaces");
    start.ArgumentList.Add("probe://open/12");
    start.ArgumentList.Add("--forward");
    start.ArgumentList.Add(new Uri(Check.WarmPath).AbsoluteUri);
    start.ArgumentList.Add(Path.ChangeExtension(Check.WarmPath, ".txt"));
    if (args.Contains("--chromium")) start.ArgumentList.Add("--chromium");
    var secondary = Process.Start(start)!;
    _ = ObserveExitAsync(secondary);
};
app.Activated += values => { Check.Activated = values.Length >= 6 && values[1] == "file with spaces"; };
app.DeepLinkOpened += link => {
    if (link == "probe://open/12") Check.Link.TrySetResult();
    else smoke.Fail("Unexpected deep link.");
};
app.FileOpened += path => {
    if (path == Check.WarmPath) Check.File.TrySetResult();
    else smoke.Fail("Unexpected opened document.");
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
    internal static readonly TaskCompletionSource File = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static string WarmPath = null!;
    internal static volatile string LastStage = "starting the desktop host";
    /// <summary>Subscribe only after the native host has received the link and the sender has exited.</summary>
    [JsFunction] public static async Task WaitForForwarding(CancellationToken cancellationToken) {
        await Task.WhenAll(Link.Task, File.Task, Exited.Task).WaitAsync(cancellationToken);
        Smoke.WaitingFor("the delayed frontend subscriptions and desktop checks");
    }
    /// <summary>Report an integration checkpoint without logging user arguments.</summary>
    [JsFunction] public static void Stage(string name) {
        LastStage = name;
        Console.WriteLine($"Activation probe: {name}");
    }
    /// <summary>Return the frontend result to the primary process.</summary>
    [JsFunction] public static void Finish(bool ok) {
        if (ok && Activated && Link.Task.IsCompletedSuccessfully && File.Task.IsCompletedSuccessfully && Exited.Task.IsCompletedSuccessfully) Smoke.Pass();
        else Smoke.Fail($"JS={ok}, arguments={Activated}, link={Link.Task.IsCompletedSuccessfully}, exited={Exited.Task.IsCompletedSuccessfully}");
    }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Sharpite activation probe<script type="module">
import {desktop, finish, stage, waitForForwarding} from "./sharpite/bindings.js";
try {
  const values = await desktop.activation.getInitialArguments();
  const initialFiles = await desktop.activation.getInitialFiles();
  await stage("initial arguments received");
  await waitForForwarding();
  const later = new Promise(resolve => desktop.activation.onActivated(resolve));
  const link = new Promise(resolve => desktop.activation.onDeepLink(resolve));
  const opened = new Promise(resolve => desktop.activation.onFileOpened(resolve));
  await stage("activation listeners attached");
  const [forwarded, deepLink, file] = await Promise.all([later, link, opened]);
  await stage("arguments, deep link and opened document received");
  await desktop.storage.clear("cache");
  await stage("browser cache clear requested");
  await desktop.windowState.save();
  await desktop.windowState.reset();
  await stage("window placement reset");
  const hostName = await desktop.os.getHostName();
  if (hostName !== null && (typeof hostName !== "string" || hostName.length === 0)) throw new Error("Invalid host name response");
  await stage("host name permission exercised");
  const platform = (await desktop.app.getInfo()).platform;
  await stage("app info received");
  if (platform === "windows") {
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
  const checks = {
    initialCount: initialFiles.length === 1,
    initialPath: initialFiles[0] === values[1],
    argument: forwarded[1] === "file with spaces",
    deepLink: deepLink === "probe://open/12",
    warmPath: file.split(/[/\\]/).pop() === 'Warm open #2.spdoc',
  };
  const failures = Object.keys(checks).filter(key => !checks[key]);
  if (failures.length) await stage("unexpected activation fields: " + failures.join(", ") + " (initial files: " + initialFiles.length + ")");
  await finish(failures.length === 0);
} catch (error) {
  const reason = ['forbidden', 'desktop_unavailable', 'timeout', 'invalid_arguments'].includes(error?.message)
    ? error.message : error?.name ?? 'unknown';
  await stage('frontend exception: ' + reason);
  await finish(false);
}
</script></body></html>
'@
$properties = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build $probe -c Release -m:1 -p:UseSharedCompilation=false -v:q @properties
$suffix = if ($IsWindows) { '.exe' } else { '' }
$document = Join-Path (Resolve-Path $probe).Path 'Cold open #1.spdoc'
Set-Content -LiteralPath $document 'Fixture document'
$options = @([Guid]::NewGuid().ToString('N'), $document)
if ($Chromium) { $options += '--chromium' }
if ($WebView2SingleSignOn) { $options += '--webview2-sso' }
Invoke-SharpiteSmoke "$probe/bin/Release/net11.0/ActivationProbe$suffix" $options
