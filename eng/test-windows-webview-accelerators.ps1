#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $CheckKeyboard,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'This probe requires Windows WebView2.' }
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profile.' }
if ($CheckKeyboard) {
    $probeOptions = @{ CheckKeyboard = $true; CheckAccelerators = $true; BuildOnly = $BuildOnly }
    if ($RuntimeIdentifier) { $probeOptions.RuntimeIdentifier = $RuntimeIdentifier }
    & "$PSScriptRoot/test-windows-webview-zoom.ps1" @probeOptions
    if ($LASTEXITCODE -eq 77) { exit 77 }
    return
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/webview-accelerators-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'AcceleratorProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

var architecture = args.FirstOrDefault(value => value.StartsWith("--architecture=", StringComparison.Ordinal));
if (architecture is not null &&
    !architecture["--architecture=".Length..].Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
    throw new PlatformNotSupportedException($"Expected {architecture}, got {RuntimeInformation.ProcessArchitecture}.");
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.accelerators.PROBE_ID", "WebView2 accelerator probe")
    .CaptureFrontendErrors()
    .MainWindow(w => w.Profile("shared").Navigate("/?ordinary"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null) { Console.WriteLine("PASS: ordinary and accelerator-disabled WebView2 windows loaded with the same profile"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("ordinary page");
app.Run();

/// <summary>Coordinates page readiness after WebView2 configuration.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static string expected = "ordinary";

    /// <summary>Opens the configured peer after the ordinary page loads.</summary>
    [JsFunction]
    public static void Seen(string phase) => App.Dispatch(() =>
    {
        if (phase != expected) { Smoke.Fail($"Expected {expected}, got {phase}"); return; }
        if (phase == "ordinary")
        {
            expected = "disabled";
            Smoke.WaitingFor("accelerator-disabled page");
            App.OpenWindow("disabled", w => w.Profile("shared").Navigate("/?disabled")
                .DisableWebView2BrowserAcceleratorKeys());
        }
        else Smoke.Pass();
    });
}
'@).Replace('PROBE_ID', $id))
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>WebView2 accelerator probe</title>
<script type="module">
import { seen } from '/sharpite/bindings.js';
await seen(location.search.slice(1));
</script>
'@
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$arguments = @()
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
    $arguments += "--architecture=$($RuntimeIdentifier.Substring(4))"
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/AcceleratorProbe.exe"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75
