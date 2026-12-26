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
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
$package = Join-Path $cache 'microsoft.web.webview2/1.0.3719.77/build/native'
if (-not (Test-Path (Join-Path $package 'include/WebView2.h'))) { throw 'WebView2 1.0.3719.77 is required in the NuGet package cache.' }
$PSNativeCommandUseErrorActionPreference = $true
$target = switch ($Architecture) {
    x86   { 'i686-pc-windows-msvc' }
    x64   { 'x86_64-pc-windows-msvc' }
    arm64 { 'aarch64-pc-windows-msvc' }
}
$manifest = Join-Path $PSScriptRoot 'Cargo.toml'
$build = if ($env:CARGO_TARGET_DIR) { [IO.Path]::GetFullPath($env:CARGO_TARGET_DIR) }
    else { [IO.Path]::GetFullPath("$PSScriptRoot/../artifacts/rust-native") }
$argsCommon = @('--manifest-path', $manifest, '--locked', '--target', $target, '--target-dir', $build)
$previousFlags = $env:RUSTFLAGS
try {
    # All helpers ship standalone, including the MSI action and updater.
    $env:RUSTFLAGS = "$previousFlags -C target-feature=+crt-static".Trim()
    cargo build @argsCommon --release -p sharpite_native -p sharpite_msi
    cargo build @argsCommon --profile updater -p sharpite_update
    $release = Join-Path $build "$target/release"
    New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
    Copy-Item -LiteralPath "$build/$target/updater/sharpite_update.exe" -Destination $OutputDirectory -Force
    foreach ($file in 'sharpite_native.dll', 'sharpite_msi_webview2.dll') {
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
        }
    }
} finally {
    $env:RUSTFLAGS = $previousFlags
}
