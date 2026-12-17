#Requires -Version 7.3
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $Chromium
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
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
    $start = [Diagnostics.ProcessStartInfo]::new($executable)
    $start.UseShellExecute = $false
    $start.ArgumentList.Add('--smoke')
    if ($Chromium) { $start.ArgumentList.Add('--chromium') }
    $app = [Diagnostics.Process]::Start($start)
    try {
        if (-not $app.WaitForExit(60000)) {
            $app.Kill($true)
            throw 'The Razor Interop demo failed to close within 60 seconds.'
        }
        if ($app.ExitCode -ne 0) { throw "Razor Interop demo failed with exit code $($app.ExitCode)." }
    } finally { $app.Dispose() }
} finally { Pop-Location }
