#Requires -Version 7.3
param(
    [Parameter(Mandatory)] [string] $RuntimePath,
    [string] $NativeAdapterDirectory,
    [switch] $PublishAot
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Run this probe in a graphical Windows session.' }
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
$runtime = (Resolve-Path -LiteralPath $RuntimePath).Path
if (!(Test-Path -LiteralPath (Join-Path $runtime 'msedgewebview2.exe') -PathType Leaf)) {
    throw 'RuntimePath must contain the extracted Microsoft Fixed Version WebView2 Runtime for this machine.'
}
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/fixed-webview2-probe-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'FixedWebView2Probe.csproj'
Set-Content -LiteralPath $project @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup><ProjectReference Include="../../src/Sharpite/Sharpite.csproj" /></ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content -LiteralPath "$probe/Program.cs" (@'
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.fixedwebview2.PROBE_ID", "Fixed WebView2 probe");
if (args.Contains("--fixed")) builder.UseFixedWebView2Runtime();
if (args.Contains("--sso")) builder.UseWebView2SingleSignOn();
if (args.Contains("--missing")) builder.UseFixedWebView2Runtime("missing runtime");
builder.MainWindow(w => w.Profile("fixed-webview2-probe"));
using var app = builder.Build();
app.Error += error => Console.Error.WriteLine($"{error.Source}: {error.Message}");
try { app.Run(); }
catch (InvalidOperationException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
return 0;

/// <summary>Confirms a successful request from the packaged page.</summary>
public static class Probe
{
    /// <summary>Echoes the page's probe message.</summary>
    [JsFunction]
    public static string Respond(string text) => text;

    /// <summary>Records the value the page received from the first bridge call.</summary>
    [JsFunction]
    public static void Completed(string text) =>
        File.WriteAllText(Environment.GetEnvironmentVariable("SHARPITE_FIXED_WEBVIEW2_REPORT")!, text);
}
'@).Replace('PROBE_ID', $id)
Set-Content -LiteralPath "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Fixed WebView2 probe</title>
<script type="module">
import { completed, respond } from '/sharpite/bindings.js';
await completed(await respond('fixed-webview2-bridge'));
</script>
'@

$output = Join-Path $probe 'publish'
$options = @('-c', 'Release', '-r', $rid, '--self-contained', 'true', '-o', $output, '-m:1',
    '-p:UseSharedCompilation=false', "-p:SharpiteWebView2RuntimePath=$runtime", '-warnaserror', '-v:q')
if ($NativeAdapterDirectory) {
    $adapter = (Resolve-Path -LiteralPath $NativeAdapterDirectory).Path
    $options += "-p:_SpNative=$adapter"
}
if ($PublishAot) {
    $options += @('-p:PublishAot=true', '-p:JsonSerializerIsReflectionEnabledByDefault=false')
} else {
    $options += @('-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
}
dotnet publish $project @options
$appHost = Join-Path $output 'FixedWebView2Probe.exe'
$expectedExe = Join-Path $output 'webview2/msedgewebview2.exe'
if (!(Test-Path -LiteralPath $expectedExe -PathType Leaf)) { throw 'Fixed WebView2 was not staged outside the apphost.' }

function Invoke-BrowserProbe([string] $Mode) {
    $report = Join-Path $probe "bridge-$Mode.txt"
    $start = [Diagnostics.ProcessStartInfo]::new($appHost)
    $start.WorkingDirectory = $probe
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardError = $true
    $start.Environment['SHARPITE_FIXED_WEBVIEW2_REPORT'] = $report
    $start.Environment['WEBVIEW2_USER_DATA_FOLDER'] = Join-Path $probe "profile-$Mode"
    $start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = Join-Path $probe 'native-extraction'
    [void] $start.Environment.Remove('WEBVIEW2_BROWSER_EXECUTABLE_FOLDER')
    if ($Mode.StartsWith('fixed')) { $start.ArgumentList.Add('--fixed') }
    if ($Mode.EndsWith('-sso')) { $start.ArgumentList.Add('--sso') }
    if ($Mode -eq 'missing') { $start.ArgumentList.Add('--missing') }
    $app = [Diagnostics.Process]::Start($start)
    $stderr = $app.StandardError.ReadToEndAsync()
    try {
        if ($Mode -eq 'missing') {
            if (!$app.WaitForExit(15000) -or $app.ExitCode -ne 1 -or
                $stderr.GetAwaiter().GetResult() -notmatch 'Deploy the complete Fixed Version runtime' -or
                (Test-Path -LiteralPath $report)) {
                throw 'An explicitly missing fixed runtime did not fail before the webview opened.'
            }
            Write-Output 'PASS: An explicitly missing Fixed Version runtime failed with a deployment diagnostic.'
            return
        }

        $deadline = [DateTime]::UtcNow.AddSeconds(35)
        while (!(Test-Path -LiteralPath $report) -and !$app.HasExited -and [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 100
        }
        if ($app.HasExited) { throw "$Mode probe exited: $($stderr.GetAwaiter().GetResult())" }
        if (!(Test-Path -LiteralPath $report) -or (Get-Content -Raw -LiteralPath $report) -ne 'fixed-webview2-bridge') {
            throw "$Mode WebView2 did not complete the generated binding call."
        }
        $browser = Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe' AND ParentProcessId=$($app.Id)" |
            Where-Object ExecutablePath | Select-Object -First 1
        if (!$browser) { throw "$Mode WebView2 did not expose a child browser executable." }
        $usesFixed = [string]::Equals($browser.ExecutablePath, $expectedExe, [StringComparison]::OrdinalIgnoreCase)
        if ($usesFixed -ne $Mode.StartsWith('fixed')) {
            throw "$Mode WebView2 used unexpected browser path '$($browser.ExecutablePath)'."
        }
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($browser.ExecutablePath).FileVersion
        Write-Output "PASS: $Mode $version responded through the packaged bridge using $($browser.ExecutablePath)"
    } finally {
        if (!$app.HasExited -and (!$app.CloseMainWindow() -or !$app.WaitForExit(5000))) { $app.Kill($true) }
        $app.Dispose()
    }
}

Invoke-BrowserProbe 'missing'
Invoke-BrowserProbe 'fixed'
Invoke-BrowserProbe 'evergreen'
Invoke-BrowserProbe 'fixed-sso'
Invoke-BrowserProbe 'evergreen-sso'
