param(
    [string] $OutputDirectory,
    [ValidateSet('x86', 'x64', 'arm64')]
    [string] $Architecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant(),
    [switch] $BuildTests
)
$ErrorActionPreference = 'Stop'
$hostArchitecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
if ($hostArchitecture -notin 'x64', 'arm64') { throw 'Run this script with x64 or ARM64 PowerShell.' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot "../artifacts/native/win-$Architecture" }
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$PSNativeCommandUseErrorActionPreference = $true
$cache = if ($env:NUGET_PACKAGES) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($env:NUGET_PACKAGES)
} else {
    Push-Location "$PSScriptRoot/.."
    try { $nugetOutput = @(dotnet nuget locals global-packages --list --force-english-output) }
    finally { Pop-Location }
    if ($nugetOutput.Count -ne 1 -or $nugetOutput[0] -notmatch '^global-packages:\s+(.+)$') {
        throw 'Could not determine the NuGet global packages folder.'
    }
    $Matches[1].Trim()
}
$package = Join-Path $cache 'microsoft.web.webview2/1.0.3719.77/build/native'
if (-not (Test-Path (Join-Path $package 'include/WebView2.h'))) { throw 'WebView2 1.0.3719.77 is required in the NuGet package cache.' }
$target = switch ($Architecture) {
    x86   { 'i686-pc-windows-msvc' }
    x64   { 'x86_64-pc-windows-msvc' }
    arm64 { 'aarch64-pc-windows-msvc' }
}
$manifest = Join-Path $PSScriptRoot 'Cargo.toml'
$build = if ($env:CARGO_TARGET_DIR) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($env:CARGO_TARGET_DIR) }
    else { [IO.Path]::GetFullPath("$PSScriptRoot/../artifacts/rust-native") }
$argsCommon = @('--manifest-path', $manifest, '--locked', '--target', $target, '--target-dir', $build)
$previousFlags = $env:RUSTFLAGS
$previousEncodedFlags = $env:CARGO_ENCODED_RUSTFLAGS
$previousNugetPackages = $env:NUGET_PACKAGES
try {
    # All helpers ship standalone, including the MSI action and updater.
    $env:NUGET_PACKAGES = $cache
    if ($null -ne [Environment]::GetEnvironmentVariable('CARGO_ENCODED_RUSTFLAGS', 'Process')) {
        $prefix = if ($env:CARGO_ENCODED_RUSTFLAGS) { "$($env:CARGO_ENCODED_RUSTFLAGS)`u{1f}" } else { '' }
        $env:CARGO_ENCODED_RUSTFLAGS = "${prefix}-C`u{1f}target-feature=+crt-static"
    } else {
        $env:RUSTFLAGS = "$previousFlags -C target-feature=+crt-static".Trim()
    }
    cargo build @argsCommon --release -p sharpite_native -p sharpite_msi
    cargo build @argsCommon --profile updater -p sharpite_update
    $release = Join-Path $build "$target/release"
    New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
    Copy-Item -LiteralPath "$build/$target/updater/sharpite_update.exe" -Destination $OutputDirectory -Force
    foreach ($file in 'sharpite_native.dll', 'sharpite_msi_webview2.dll', 'sharpite_msi_evergreen.exe') {
        Copy-Item -LiteralPath (Join-Path $release $file) -Destination $OutputDirectory -Force
    }
    foreach ($file in 'LICENSE.txt', 'NOTICE.txt') {
        Copy-Item -LiteralPath (Join-Path $package "../../$file") -Destination $OutputDirectory -Force
    }
    if ($BuildTests) {
        $tests = [IO.Path]::GetFullPath("$PSScriptRoot/../artifacts/native-tests/win-$Architecture")
        New-Item -ItemType Directory -Force $tests | Out-Null
        $probes = @('tray-shell')
        if ($Architecture -eq 'x86') { $probes += 'windows-x86-abi' }
        foreach ($probe in $probes) {
            cargo build @argsCommon --release -p sharpite_windows_probes --bin $probe
            Copy-Item -LiteralPath "$release/$probe.exe" -Destination $tests -Force
        }
        if ($Architecture -eq $hostArchitecture -or ($Architecture -eq 'x86' -and $hostArchitecture -eq 'x64')) {
            cargo test @argsCommon --release --workspace
            cargo test @argsCommon --profile updater -p sharpite_update
        } else {
            Write-Host "Skipping Windows $Architecture Rust tests on $hostArchitecture host; run them on a supported target host."
        }
    }
} finally {
    $env:RUSTFLAGS = $previousFlags
    $env:CARGO_ENCODED_RUSTFLAGS = $previousEncodedFlags
    $env:NUGET_PACKAGES = $previousNugetPackages
}
