#Requires -Version 7.3
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $Chromium
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
. "$PSScriptRoot/smoke.ps1"
Push-Location "$PSScriptRoot/.."
try {
    $project = 'samples/Sharpite.RazorInteropDemo'
    bun install --cwd web --frozen-lockfile
    bun run --cwd web build
    bun install --cwd "$project/frontend" --frozen-lockfile
    dotnet build $project -c $Configuration "-p:SharpiteBundleChromium=$($Chromium.IsPresent)"
    bun run --cwd "$project/frontend" check

    $extension = if ($IsWindows) { '.exe' } else { '' }
    $executable = (Resolve-Path "$project/bin/$Configuration/net11.0/Sharpite.RazorInteropDemo$extension").Path
    $options = @('--smoke')
    if ($Chromium) { $options += '--chromium' }
    Invoke-SharpiteSmoke $executable $options
} finally { Pop-Location }
