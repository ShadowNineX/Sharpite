#Requires -Version 7.3
[CmdletBinding()]
param([switch] $Chromium, [switch] $Aot)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"

$platform = if ($IsWindows) { 'win' } elseif ($IsLinux) { 'linux' } elseif ($IsMacOS) { 'osx' }
    else { throw 'The SQL probe requires a desktop host.' }
$architecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
$root = (Resolve-Path "$PSScriptRoot/..").Path
$project = Join-Path $root 'tests/Fixtures/DesktopSqlProbe/DesktopSqlProbe.csproj'
$fixture = Join-Path $root "artifacts/desktop-sql-$([Guid]::NewGuid().ToString('N'))"
$output = Join-Path $fixture 'app'
$database = Join-Path $fixture 'database'
$properties = @(
    if ($Chromium) { '-p:SharpiteBundleChromium=true' }
    if ($Aot) { '-p:PublishAot=true' }
)
dotnet publish $project -c Release -r "$platform-$architecture" --self-contained true -o $output -p:UseSharedCompilation=false -p:NuGetAuditMode=all -warnaserror -v:q @properties

$apphost = if ($IsWindows) { Join-Path $output 'DesktopSqlProbe.exe' } else { Join-Path $output 'DesktopSqlProbe' }
$profile = $env:WEBVIEW2_USER_DATA_FOLDER
try {
    if ($IsWindows) { $env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $fixture 'webview' }
    foreach ($phase in 'base', 'upgrade', 'rollback', 'drift', 'erased') {
        $options = @($database, $phase)
        if ($Chromium) { $options += '--chromium' }
        Invoke-SharpiteSmoke $apphost $options -TimeoutSeconds 60
    }
} finally {
    if ($IsWindows) { $env:WEBVIEW2_USER_DATA_FOLDER = $profile }
}
