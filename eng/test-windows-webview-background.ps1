#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier,
    [string] $NativeAdapterDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Run this probe on Windows with WebView2.' }
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profile.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/webview-background-$id"
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
    [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'BackgroundProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>WebView2 background probe</title>'
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (args.Length != 1 || args[0] != RuntimeInformation.RuntimeIdentifier)
    throw new PlatformNotSupportedException($"Expected matching Windows RID, got {RuntimeInformation.RuntimeIdentifier}.");

using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.background.PROBE_ID", "WebView2 background probe")
    .MainWindow(w => w.Profile("shared"))
    .Window("transparent", w => w.Profile("shared").TransparentBackground())
    .Build();
Environment.ExitCode = 1;
int completed = 0;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: WebView2 verified opaque, normalized-alpha and transparent background colors in same-profile windows");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window => _ = Verify(window);
smoke.Begin("changing the native properties of two windows");
app.Run();

async Task Verify(Window window)
{
    try
    {
        int result;
        if (window.Name == "main")
        {
            await window.SetWebViewBackgroundColorAsync(31, 77, 149, 128);
            try
            {
                await window.SetWebViewBackgroundColorAsync(0, 0, 0, 0);
                throw new InvalidOperationException("The opaque window accepted a fully transparent background.");
            }
            catch (InvalidOperationException exception) when (exception.Message.Contains("requires a transparent window", StringComparison.Ordinal))
            {
            }
            result = 1;
        }
        else
        {
            await window.SetWebViewBackgroundColorAsync(203, 61, 25);
            await window.SetWebViewBackgroundColorAsync(0, 0, 0, 0);
            result = 2;
        }
        if ((Interlocked.Or(ref completed, result) | result) == 3) smoke.Pass();
    }
    catch (Exception exception) { smoke.Fail(exception.Message); }
}
'@).Replace('PROBE_ID', $id))

$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$properties = @('-m:1', '-p:UseSharedCompilation=false', '-v:q')
if ($NativeAdapterDirectory) {
    $properties += "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)"
}
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $rid --self-contained true -o $output @properties
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release @properties
}
$exe = "$output/BackgroundProbe.exe"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe @($rid) -TimeoutSeconds 75
