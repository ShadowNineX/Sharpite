#Requires -Version 7.3
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$extension = if ($IsWindows) { '.exe' } else { '' }

function Invoke-ChromiumSmoke([string] $File, [string[]] $Options) {
    $start = [Diagnostics.ProcessStartInfo]::new((Resolve-Path $File).Path)
    $start.UseShellExecute = $false
    foreach ($arg in @('--chromium', '--smoke') + $Options) { $start.ArgumentList.Add($arg) }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $app = [Diagnostics.Process]::Start($start)
    try {
        if (!$app.WaitForExit(60000)) {
            $app.Kill($true)
            throw "$File failed to close within 60 seconds."
        }
        if ($app.ExitCode) { throw "$File exited with code $($app.ExitCode)." }
        Write-Host "$File ran the Chromium smoke test in $($timer.ElapsedMilliseconds) ms."
    } finally { $app.Dispose() }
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
        $options = if ($sample -eq 'Sharpite.Demo') { @('--no-tray', '--two-windows') } else { @() }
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
    Invoke-ChromiumSmoke "$aot/Sharpite.Demo$extension" @('--no-tray', '--two-windows')

    # Exercise the actual Vite server and its loopback origin in Debug as well.
    $previous = $env:SHARPITE_TEST_NAVIGATION
    try {
        $env:SHARPITE_TEST_NAVIGATION = '1'
        dotnet run --project samples/Sharpite.RazorInteropDemo -p:SharpiteBundleChromium=true -- --chromium --smoke --check-navigation
    } finally { $env:SHARPITE_TEST_NAVIGATION = $previous }
} finally {
    Pop-Location
}
