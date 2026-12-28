#Requires -Version 7.3
param(
    [Parameter(Mandatory)] [string] $EdgeDriverPath,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Run this qualification in a graphical Windows session.' }
$driver = (Resolve-Path -LiteralPath $EdgeDriverPath).Path
$signature = Get-AuthenticodeSignature -LiteralPath $driver
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.GetNameInfo(
    [Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) -ne 'Microsoft Corporation') {
    throw 'EdgeDriver must have a valid Microsoft Corporation signature.'
}
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/webdriver-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/WebDriverProbe.csproj"
Set-Content $project @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup><ProjectReference Include="../../src/Sharpite/Sharpite.csproj" /></ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content "$probe/Program.cs" (@'
using System.Runtime.InteropServices;
using Sharpite;
const string expectedRuntime = "PROBE_RID";
if (expectedRuntime.Length > 0 && RuntimeInformation.RuntimeIdentifier != expectedRuntime)
    throw new InvalidOperationException($"Expected {expectedRuntime}, got {RuntimeInformation.RuntimeIdentifier}.");
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.webdriver.PROBE_ID", "WebDriver probe")
    .MainWindow(w => w.Profile("webdriver-probe"))
    .Build();
app.Run();

/// <summary>Provides a native response to the WebDriver test page.</summary>
public static class Probe
{
    /// <summary>Returns the value used to verify the generated binding.</summary>
    [JsFunction]
    public static string Respond() => "bridge ok";
}
'@).Replace('PROBE_ID', $id).Replace('PROBE_RID', [string] $RuntimeIdentifier)
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>WebDriver probe</title>
<button id="button">Click</button><output id="result">waiting</output>
<script type="module">
import { respond } from '/sharpite/bindings.js';
document.querySelector('#button').addEventListener('click', async event => {
  document.querySelector('#result').textContent = `${event.isTrusted ? 'trusted click' : 'synthetic click'}: ${await respond()}`;
});
document.querySelector('#button').id = 'ready';
</script>
'@
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Debug -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
} else {
    $output = "$probe/bin/Debug/net11.0"
    dotnet build $project -c Debug -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/WebDriverProbe.exe"
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$start = [Diagnostics.ProcessStartInfo]::new($driver)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.ArgumentList.Add("--port=$port")
foreach ($name in @('WEBVIEW2_USER_DATA_FOLDER', 'WEBVIEW2_BROWSER_EXECUTABLE_FOLDER', 'WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS',
    'WEBVIEW2_RELEASE_CHANNEL_PREFERENCE', 'WEBVIEW2_CHANNEL_SEARCH_KIND', 'WEBVIEW2_RELEASE_CHANNELS',
    'WEBVIEW2_PIPE_FOR_SCRIPT_DEBUGGER', 'WEBVIEW2_WAIT_FOR_SCRIPT_DEBUGGER')) { [void] $start.Environment.Remove($name) }
$start.Environment['WEBVIEW2_USER_DATA_FOLDER'] = "$probe/profile"
$start.Environment['MSEDGEDRIVER_TELEMETRY_OPTOUT'] = '1'
$process = [Diagnostics.Process]::Start($start)
$base = "http://127.0.0.1:$port"
$session = $null
$closeError = $null
try {
    $ready = $false
    for ($i = 0; $i -lt 100; $i++) {
        if ($process.HasExited) { throw 'EdgeDriver exited before becoming ready.' }
        try { $null = Invoke-RestMethod "$base/status" -TimeoutSec 1; $ready = $true; break } catch { Start-Sleep -Milliseconds 100 }
    }
    if (!$ready) { throw 'EdgeDriver did not become ready.' }
    $capabilities = @{ capabilities = @{ alwaysMatch = @{ browserName = 'webview2'; 'ms:edgeOptions' = @{ binary = $exe; webviewOptions = @{ userDataFolder = "$probe/profile" } } } } } | ConvertTo-Json -Depth 10 -Compress
    $response = Invoke-RestMethod "$base/session" -Method Post -ContentType 'application/json' -Body $capabilities -TimeoutSec 60
    $session = $response.value.sessionId
    if (!$session) { throw 'WebDriver did not return a session ID.' }
    $null = Invoke-RestMethod "$base/session/$session/timeouts" -Method Post -ContentType 'application/json' -Body '{"implicit":10000}' -TimeoutSec 15
    $button = Invoke-RestMethod "$base/session/$session/element" -Method Post -ContentType 'application/json' -Body '{"using":"css selector","value":"#ready"}' -TimeoutSec 15
    $element = $button.value.'element-6066-11e4-a52e-4f735466cecf'
    $null = Invoke-RestMethod "$base/session/$session/element/$element/click" -Method Post -ContentType 'application/json' -Body '{}' -TimeoutSec 15
    $result = Invoke-RestMethod "$base/session/$session/element" -Method Post -ContentType 'application/json' -Body '{"using":"css selector","value":"#result"}' -TimeoutSec 15
    $resultId = $result.value.'element-6066-11e4-a52e-4f735466cecf'
    $text = ''
    for ($i = 0; $i -lt 100; $i++) {
        $text = (Invoke-RestMethod "$base/session/$session/element/$resultId/text" -TimeoutSec 15).value
        if ($text -eq 'trusted click: bridge ok') { break }
        Start-Sleep -Milliseconds 100
    }
    if ($text -ne 'trusted click: bridge ok') { throw "Unexpected click result: $text" }
} finally {
    if ($session) { try { Invoke-RestMethod "$base/session/$session" -Method Delete -TimeoutSec 10 | Out-Null } catch { $closeError = $_ } }
    if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
    $process.Dispose()
    Get-Process -Name WebDriverProbe -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | ForEach-Object { $_.Kill(); $_.WaitForExit(); $_.Dispose() }
}
if ($closeError) { throw "Could not close the WebDriver session: $closeError" }
Write-Host 'PASS: EdgeDriver delivered a trusted click, the generated native binding responded, and the session closed.'
