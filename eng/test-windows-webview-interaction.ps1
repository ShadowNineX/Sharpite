#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'This probe requires Windows WebView2.' }
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profiles.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/webview-interaction-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'InteractionProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (args.FirstOrDefault(value => value.StartsWith("--architecture=", StringComparison.Ordinal)) is { } architecture &&
    !architecture["--architecture=".Length..].Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
    throw new PlatformNotSupportedException($"Expected {architecture}, got {RuntimeInformation.ProcessArchitecture}.");
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.interaction.PROBE_ID", "WebView2 interaction probe")
    .MainWindow(window => window.Profile("fixture"))
    .Window("enabled", window => window.Profile("fixture").AllowWebView2SwipeNavigation().EnableWebView2PasswordAutosave())
    .Window("disabled", window => window.Profile("fixture").AllowWebView2SwipeNavigation(false).EnableWebView2PasswordAutosave(false))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: WebView2 verified explicit swipe and password autosave settings before navigation on both isolated profiles.");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var ready = new HashSet<string>();
app.Error += error => smoke.Fail($"{error.WindowName ?? "host"}: {error.Message}");
app.WindowReady += window =>
{
    ready.Add(window.Name);
    if (ready.SetEquals(["main", "enabled", "disabled"])) smoke.Pass();
};
smoke.Begin("WebView2 interaction windows");
app.Run();
'@).Replace('PROBE_ID', $id))
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>WebView2 interaction probe</title>'
$arguments = @()
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
    $arguments += "--architecture=$($RuntimeIdentifier.Substring(4))"
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$executable = "$output/InteractionProbe.exe"
if ($BuildOnly) { $executable; return }
Invoke-SharpiteSmoke $executable $arguments -TimeoutSeconds 75
