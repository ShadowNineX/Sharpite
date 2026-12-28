#Requires -Version 7.3
param([string] $Configuration = 'Debug', [switch] $Chromium, [switch] $BuildOnly,
    [ValidateSet('win-x86')] [string] $RuntimeIdentifier)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($RuntimeIdentifier -and (!$IsWindows -or $Chromium)) { throw 'The win-x86 fixture requires Windows WebView2.' }
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/restart-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/RestartProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Text.Json;
using Sharpite;
using Sharpite.Samples;
using System.Runtime.InteropServices;

var chromium = args.Length == 8 && args[^1] == "--chromium";
var launchArgs = chromium ? args[..^1] : args;
if (launchArgs is not [var status, var directory, "file with spaces", "", "quoted \"value\"", "probe://open/12", var mode] ||
    Path.GetFullPath(Environment.CurrentDirectory) != Path.GetFullPath(directory))
    throw new InvalidOperationException("The launch arguments or working directory changed.");
if (File.Exists(Path.Combine(status, "expect-x86")) && RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException("The restart fixture must run in an x86 process.");
if (mode == "dev" && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SHARPITE_DEV_ROOT")))
    throw new InvalidOperationException("The development supervisor did not launch this process.");

var firstPath = Path.Combine(status, "first");
var first = !File.Exists(firstPath);
var pid = Environment.ProcessId.ToString();
if (first) File.WriteAllText(firstPath, pid);
else
{
    var predecessor = File.ReadAllText(firstPath);
    if (predecessor == pid || File.ReadAllText(Path.Combine(status, "stopped")) != predecessor ||
        File.ReadAllText(Path.Combine(status, "disposed")) != predecessor)
        throw new InvalidOperationException("The new process started before the first finished its desktop cleanup.");
    using var second = new FileStream(Path.Combine(status, "second"), FileMode.CreateNew);
}

var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.restart." + Path.GetFileName(status), "Restart probe")
    .UseSingleInstance().DeepLink("probe").CaptureFrontendErrors()
    .AddStore("prefs", new() { AutoSaveDelay = null })
    .AddStore("catalog")
    .MainWindow(w => w.Profile("restart").AllowDesktop(DesktopAccess.AppRestart | DesktopAccess.Activation)
        .AllowStore("prefs").AllowStore("catalog", JsonStoreAccess.Read).AllowStore("inbox", JsonStoreAccess.Write));
if (chromium) builder.UseBackend(WebViewBackend.Chromium);
if (first) builder.Services.AddHostedService(_ => new ShutdownProbe(status, pid));
using (var app = builder.Build())
using (var smoke = new SmokeTest(TimeProvider.System, 20, error =>
{
    if (error is not null)
    {
        File.WriteAllText(Path.Combine(status, "error"), error);
        Environment.ExitCode = 1;
        app.Quit();
    }
}))
{
    Check.App = app;
    app.OpenStore("inbox");
    Check.First = first;
    Check.Smoke = smoke;
    app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
    app.WindowReady += _ => smoke.Begin("the restart probe frontend");
    // The restart must keep the original directory even if the app changes it while running.
    if (first) Environment.CurrentDirectory = status;
    app.Run();
}
if (!first && Check.Passed) File.WriteAllText(Path.Combine(status, "pass"), pid);

sealed class ShutdownProbe(string status, string pid) : IHostedService, IDisposable
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(150, cancellationToken);
        File.WriteAllText(Path.Combine(status, "stopped"), pid);
    }
    public void Dispose() => File.WriteAllText(Path.Combine(status, "disposed"), pid);
}

/// <summary>Bindings for the live restart probe.</summary>
public static class Check
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    internal static bool First, Passed;

    /// <summary>Reports whether this process must request a restart.</summary>
    [JsFunction] public static bool IsFirst() => First;

    /// <summary>Requests a restart from managed application code.</summary>
    [JsFunction] public static Task RestartFromCode() => App.RestartAsync();

    /// <summary>Edits one store authorized for the page and another that is private to the host.</summary>
    [JsFunction] public static void UpdateStoresFromCode()
    {
        App.GetStore("prefs").Write("host", JsonElement.Parse("true"));
        App.OpenStore("private").Write("private", JsonElement.Parse("true"));
    }

    /// <summary>Completes the replacement process after its frontend checks.</summary>
    [JsFunction] public static void Finish(bool ok)
    {
        if (ok && !First)
        {
            Passed = true;
            Smoke.Pass();
            App.Quit();
        }
        else Smoke.Fail("The restart probe failed its frontend checks.");
    }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Sharpite restart probe<script type="module">
import {desktop, finish, isFirst, restartFromCode, updateStoresFromCode} from "./sharpite/bindings.js";
const stores = desktop.stores;
async function forbidden(call) {
  try { await call; }
  catch (error) { if (error.message === "forbidden") return; throw error; }
  throw new Error("An unauthorized store operation succeeded.");
}
try {
  const args = await desktop.activation.getInitialArguments();
  const links = await desktop.activation.getInitialDeepLinks();
  if ((args.length !== 7 && !(args.length === 8 && args[7] === "--chromium")) ||
      args[3] !== "" || args[4] !== 'quoted "value"' || links[0] !== "probe://open/12")
    throw new Error("Initial activation changed.");
  if ((await stores.list()).join(",") !== "catalog,inbox,prefs") throw new Error("Unexpected store grants.");
  await forbidden(stores.read("private", "private"));
  await forbidden(stores.write("catalog", "key", true));
  await forbidden(stores.read("inbox", "key"));
  if (await isFirst()) {
    const changes = [];
    const unsubscribe = stores.onChanged(change => changes.push(change));
    await stores.write("inbox", "key", true);
    await stores.write("prefs", "obsolete", true);
    await stores.remove("prefs", "obsolete");
    await stores.write("prefs", "empty", null);
    await updateStoresFromCode();
    await stores.read("prefs", "host");
    unsubscribe();
    if (changes.some(change => change.store !== "prefs") ||
        !changes.some(change => change.updated.host === true) ||
        !changes.some(change => change.removed.includes("obsolete"))) throw new Error("Incorrect store notifications.");
    if (args[6] === "dev") await restartFromCode();
    else await desktop.app.restart();
  } else {
    if (!(await stores.has("prefs", "empty")) || await stores.has("prefs", "obsolete") ||
        (await stores.entries("prefs")).host !== true) throw new Error("Named store data was not restored.");
    await finish(true);
  }
} catch (error) { console.error(error); await finish(false); }
</script></body></html>
'@

$buildOptions = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
$project = "$probe/RestartProbe.csproj"
if ($RuntimeIdentifier) {
    $bin = 'published'
    dotnet publish $project -c $Configuration -r $RuntimeIdentifier --self-contained true -o "$probe/$bin" -m:1 -p:UseSharedCompilation=false -v:q
    $modes = @('apphost')
} else {
    $bin = "bin/$Configuration/net11.0"
    dotnet build $project -c $Configuration -m:1 -p:UseSharedCompilation=false -v:q @buildOptions
    $modes = @('apphost', 'dotnet')
    if ($Configuration -eq 'Debug') { $modes += 'dev' }
}
if ($BuildOnly) { $probe; return }
$suffix = if ($IsWindows) { '.exe' } else { '' }
foreach ($mode in $modes) {
    $status = Join-Path $probe "$mode-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $status | Out-Null
    if ($RuntimeIdentifier) { New-Item -ItemType File -Path "$status/expect-x86" | Out-Null }
    $entry = "./$bin/RestartProbe.dll"
    $options = switch ($mode) {
        'dotnet' { $entry }
        'dev' {
            "$root/src/Sharpite.Cli/bin/$Configuration/net11.0/Sharpite.Cli.dll"
            'dev', '--project', "$probe/RestartProbe.csproj", '-c', $Configuration, '--no-build', '--'
        }
    }
    $file = if ($mode -eq 'apphost') { "$probe/$bin/RestartProbe$suffix" } else { 'dotnet' }
    $start = [Diagnostics.ProcessStartInfo]::new($file)
    $start.WorkingDirectory = $probe
    $launchOptions = @($status, $probe, 'file with spaces', '', 'quoted "value"', 'probe://open/12', $mode)
    if ($Chromium) { $launchOptions += '--chromium' }
    foreach ($arg in (@($options) + $launchOptions)) {
        if ($null -ne $arg) { $start.ArgumentList.Add($arg) }
    }
    $child = [Diagnostics.Process]::Start($start)
    try {
        if (!$child.WaitForExit(90000)) { $child.Kill($true); throw "The $mode restart probe timed out." }
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        while ($child.ExitCode -eq 0 -and !(Test-Path "$status/pass") -and !(Test-Path "$status/error") -and
            $deadline.Elapsed.TotalSeconds -lt 55) { Start-Sleep -Milliseconds 100 }
        if (Test-Path "$status/error") { throw (Get-Content "$status/error" -Raw) }
        if ($child.ExitCode -or !(Test-Path "$status/pass")) { throw "The $mode restart probe failed in $status." }
        $label = if ($RuntimeIdentifier) { "$RuntimeIdentifier $mode" } else { $mode }
        Write-Host "PASS: $label restarted into a new single-instance process and restored the scoped store"
    } finally { $child.Dispose() }
}
