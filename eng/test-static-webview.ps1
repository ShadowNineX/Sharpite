#Requires -Version 7.3
param([switch] $Chromium, [switch] $BuildOnly, [string] $RuntimeIdentifier)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/static-webview-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/StaticWebViewProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Net;
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (args.Contains("--expect-x86") && RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException("The static webview probe requires an x86 process.");
var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.static-webview." + Guid.NewGuid().ToString("N"), "Static webview probe")
    .MainWindow(w => w.Profile("same").DisablePageJavaScript())
    .Window("control", w => w.Profile("same").Navigate("/?control"))
    .UseAssetMiddleware(next => async (window, request, token) =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path is "/ran-inline" or "/ran-external")
        {
            Probe.Mark(window, path);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        var result = await next(window, request, token);
        if (path == "/probe.css" && window.Name == "main" && result.StatusCode == HttpStatusCode.OK)
            Probe.Signal(1);
        return result;
    });
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 35, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: CSS loaded with JavaScript disabled and both scripts ran in the control window");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window =>
{
    smoke.Begin("the static page and JavaScript control");
    if (window.Name == "main") Probe.Signal(2);
};
app.Run();

static class Probe
{
    internal static SmokeTest Smoke = null!;
    private static int received, verifying;

    internal static void Mark(Window window, string path)
    {
        if (window.Name != "control")
        {
            Smoke.Fail($"Disabled page executed {path}.");
            return;
        }
        Signal(path == "/ran-inline" ? 4 : 8);
    }

    internal static void Signal(int flag)
    {
        if ((Interlocked.Or(ref received, flag) | flag) == 15 && Interlocked.Exchange(ref verifying, 1) == 0)
            _ = FinishAsync();
    }

    private static async Task FinishAsync()
    {
        await Task.Delay(250);
        Smoke.Pass();
    }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Static webview</title>
<link rel="stylesheet" href="/probe.css">
<script>fetch('/ran-inline', {cache:'no-store'});</script>
<script src="/probe.js"></script>
<h1>Static webview fixture</h1>
'@
Set-Content "$probe/frontend/probe.css" 'h1 { color: #224466; }'
Set-Content "$probe/frontend/probe.js" "fetch('/ran-external', {cache:'no-store'});"
$options = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish "$probe/StaticWebViewProbe.csproj" -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q @options
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build "$probe/StaticWebViewProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @options
}
$suffix = if ($IsWindows) { '.exe' } else { '' }
$exe = "$output/StaticWebViewProbe$suffix"
if ($BuildOnly) { $exe; return }
$arguments = @(
    if ($Chromium) { '--chromium' }
    if ($RuntimeIdentifier -eq 'win-x86') { '--expect-x86' }
)
Invoke-SharpiteSmoke $exe $arguments
