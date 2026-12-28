#Requires -Version 7.3
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$extension = if ($IsWindows) { '.exe' } else { '' }

. "$PSScriptRoot/smoke.ps1"

function Invoke-ChromiumSmoke([string] $File, [string[]] $Options) {
    $arguments = @('--chromium', '--smoke') + $Options
    if ($IsLinux -and $env:GDK_BACKEND -eq 'x11') { $arguments += '--test-x11' }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $lines = Invoke-SharpiteSmoke (Resolve-Path $File).Path $arguments -TraceChromium
    $lines -match '^(OK|PASS):|^Sharpite Chromium (\d+ (Open|Close) |shutdown )' | Write-Host
    if (!($lines -match '^Sharpite Chromium shutdown .*cleanup acknowledged: True, exit code: 0$')) {
        throw "$File did not acknowledge Chromium cleanup and exit successfully."
    }
    if ($Options -contains '--two-windows') {
        # Include the transient window and both windows still open at Quit.
        $opened = @($lines -match '^Sharpite Chromium \d+ Open ' -replace ' Open .*$', '' | Sort-Object)
        $closed = @($lines -match '^Sharpite Chromium \d+ Close ' -replace ' Close .*$', '' | Sort-Object)
        if ($opened.Count -lt 3 -or ($opened -join ',') -ne ($closed -join ',')) {
            throw "$File did not acknowledge every Chromium child before shutdown."
        }
    }
    Write-Host "$File ran the Chromium smoke test in $($timer.ElapsedMilliseconds) ms."
}

# Run after eng/build.ps1 and the platform build-chromium script.
Push-Location "$PSScriptRoot/.."
try {
    $rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    $stage = "artifacts/chromium/$rid"
    $files = Get-ChildItem $stage -File -Recurse
    $size = ($files | Measure-Object Length -Sum).Sum
    Write-Host "Staged $rid Chromium bundle contains $($files.Count) files and $size bytes."
    foreach ($sample in 'Sharpite.Demo', 'Sharpite.RazorDemo', 'Sharpite.ViteDemo', 'Sharpite.RazorInteropDemo') {
        $publish = "artifacts/chromium-tests/$sample"
        dotnet publish "samples/$sample" -c Release -o $publish -p:SharpiteBundleChromium=true -m:1
        foreach ($file in $files) {
            $path = [IO.Path]::GetRelativePath((Resolve-Path $stage).Path, $file.FullName)
            if ((Get-Item -LiteralPath "$publish/chromium/$path").Length -ne $file.Length) {
                throw "Published Chromium file has the wrong size for $path."
            }
        }
        $options = if ($sample -eq 'Sharpite.Demo') { @('--no-tray', '--two-windows', '--test-size-constraints') } else { @() }
        Invoke-ChromiumSmoke "$publish/$sample$extension" $options
        if ($IsWindows -and $sample -eq 'Sharpite.Demo') {
            & ./eng/test-snap.ps1 -Executable "$publish/$sample$extension" -Chromium
        }
    }

    $assets = 'samples/Sharpite.RazorInteropDemo/obj/Release/net11.0/sharpite/vite/assets'
    if (Select-String -Quiet -SimpleMatch '/__probe/redirect' -Path "$assets/*.js") {
        throw 'The navigation fixture was bundled with the production frontend.'
    }

    $aot = 'artifacts/chromium-tests/demo-aot'
    dotnet publish samples/Sharpite.Demo -c Release -r $rid -o $aot -p:PublishAot=true -p:SharpiteBundleChromium=true -m:1
    Invoke-ChromiumSmoke "$aot/Sharpite.Demo$extension" @('--no-tray', '--two-windows', '--test-size-constraints')
    & "$PSScriptRoot/test-restart.ps1" -Chromium
    & "$PSScriptRoot/test-exit.ps1" -Chromium
    & "$PSScriptRoot/test-owned-windows.ps1" -Chromium
    & "$PSScriptRoot/test-webview-navigation.ps1" -Chromium
    & "$PSScriptRoot/test-resident-app.ps1" -Chromium
    & "$PSScriptRoot/test-workspaces.ps1" -Chromium
    & "$PSScriptRoot/test-static-webview.ps1" -Chromium
    & "$PSScriptRoot/test-document-title.ps1" -Chromium
    if ($IsWindows -and $env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted') {
        & "$PSScriptRoot/test-windows-window-policies.ps1" -Chromium
        & "$PSScriptRoot/test-windows-dialog-severity.ps1" -Chromium
    }
    if (!$IsLinux -or $env:GDK_BACKEND -eq 'x11') { & "$PSScriptRoot/test-window-input.ps1" -Chromium }
    if ($IsWindows) { & "$PSScriptRoot/test-window-state.ps1" -Chromium }
    & "$PSScriptRoot/test-desktop-sql.ps1" -Chromium
    & "$PSScriptRoot/test-shell.ps1" -Chromium
    if ($env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted') {
        & "$PSScriptRoot/test-saved-selections.ps1" -Chromium
        if ($IsLinux) {
            $clipboard = & "$PSScriptRoot/test-clipboard.ps1" -Chromium | Select-Object -Last 1
            Invoke-SharpiteSmoke $clipboard @('--disposable-clipboard', '--chromium')
        }
    }
    & "$PSScriptRoot/test-http.ps1" -Chromium
    & "$PSScriptRoot/test-websocket.ps1" -Chromium
    & "$PSScriptRoot/test-opener.ps1" -Chromium
    & "$PSScriptRoot/test-logging.ps1" -Chromium
    & "$PSScriptRoot/test-filesystem.ps1" -Chromium
    & "$PSScriptRoot/test-activation.ps1" -Chromium
    & "$PSScriptRoot/test-asset-middleware.ps1" -Chromium
    if ($IsWindows) {
        & "$PSScriptRoot/test-asset-middleware.ps1" -Chromium -ViteDevelopment
    }
    & "$PSScriptRoot/test-resource-schemes.ps1" -Chromium
    & "$PSScriptRoot/test-positioner.ps1" -Chromium

    # Exercise the actual Vite server and its loopback origin in Debug as well.
    $previous = $env:SHARPITE_TEST_NAVIGATION
    try {
        $env:SHARPITE_TEST_NAVIGATION = '1'
        dotnet build samples/Sharpite.RazorInteropDemo -p:SharpiteBundleChromium=true
        Invoke-SharpiteSmoke dotnet @('run', '--project', 'samples/Sharpite.RazorInteropDemo', '--no-build',
            '-p:SharpiteBundleChromium=true', '--', '--chromium', '--smoke', '--check-navigation')
    } finally { $env:SHARPITE_TEST_NAVIGATION = $previous }
} finally {
    Pop-Location
}
