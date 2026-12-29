#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Run this test on Windows.' }
$repo = [IO.Path]::GetFullPath("$PSScriptRoot/..")
$outputRoot = if ($env:CODEX_BUILD_OUT) { $env:CODEX_BUILD_OUT } else { Join-Path $repo 'artifacts' }
$scratch = Join-Path $outputRoot "windows-build-paths-$([guid]::NewGuid().ToString('N'))"
$rust = Join-Path $scratch 'rust'
New-Item -ItemType Directory -Force $rust | Out-Null
Copy-Item -LiteralPath "$repo/rust/build.ps1" -Destination $rust
$previousNuget = $env:NUGET_PACKAGES
$previousTarget = $env:CARGO_TARGET_DIR
$previousTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT
try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    # Use the caller's restored package cache without changing any NuGet settings.
    if ($previousNuget) {
        $cache = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($previousNuget)
    } else {
        Push-Location $repo
        try { $line = @(dotnet nuget locals global-packages --list --force-english-output) }
        finally { Pop-Location }
        if ($line.Count -ne 1 -or $line[0] -notmatch '^global-packages:\s+(.+)$') { throw 'NuGet cache unavailable.' }
        $cache = $Matches[1].Trim()
    }
    $global:sharpiteBuildPathTest = @{ Cache = $cache.TrimEnd('\', '/'); Target = Join-Path $scratch 'relative-target' }
    # Stub only Cargo's output for this path-resolution test; production builds use Cargo.
    function cargo {
        if ($env:NUGET_PACKAGES.TrimEnd('\', '/') -ne $global:sharpiteBuildPathTest.Cache) { throw 'Incorrect NuGet cache passed to Cargo.' }
        $index = [Array]::IndexOf($args, '--target-dir')
        if ($index -lt 0 -or $args[$index + 1] -ne $global:sharpiteBuildPathTest.Target) { throw 'Incorrect Cargo target directory.' }
        $index = [Array]::IndexOf($args, '--target')
        $target = $args[$index + 1]
        foreach ($name in 'release', 'updater') { New-Item -ItemType Directory -Force "$($global:sharpiteBuildPathTest.Target)/$target/$name" | Out-Null }
        foreach ($name in 'sharpite_native.dll', 'sharpite_msi_webview2.dll', 'sharpite_msi_evergreen.exe') {
            [IO.File]::WriteAllBytes("$($global:sharpiteBuildPathTest.Target)/$target/release/$name", [byte[]](1))
        }
        [IO.File]::WriteAllBytes("$($global:sharpiteBuildPathTest.Target)/$target/updater/sharpite_update.exe", [byte[]](1))
    }
    $config = Join-Path $scratch 'NuGet.Config'
    $env:CARGO_TARGET_DIR = './relative-target'
    Push-Location $scratch
    try {
        [IO.File]::WriteAllText($config, '<configuration><config><add key="globalPackagesFolder" value="unused-cache" /></config></configuration>')
        $env:NUGET_PACKAGES = [IO.Path]::GetRelativePath($scratch, $cache)
        $relativeCache = $env:NUGET_PACKAGES
        & "$rust/build.ps1" -OutputDirectory './relative-output-override'
        if (!(Test-Path -LiteralPath "$scratch/relative-output-override/sharpite_native.dll")) { throw 'Relative output was misplaced.' }
        if (!(Test-Path -LiteralPath "$scratch/relative-output-override/sharpite_msi_evergreen.exe")) { throw 'The MSI Evergreen launcher was misplaced.' }
        if ($env:NUGET_PACKAGES -cne $relativeCache) { throw 'NuGet override was not restored.' }
        $escaped = [Security.SecurityElement]::Escape($cache)
        [IO.File]::WriteAllText($config, "<configuration><config><add key=`"globalPackagesFolder`" value=`"$escaped`" /></config></configuration>")
        $env:NUGET_PACKAGES = $null
        & "$rust/build.ps1" -OutputDirectory './relative-output-config'
        if (!(Test-Path -LiteralPath "$scratch/relative-output-config/sharpite_native.dll")) { throw 'Configured cache output was misplaced.' }
        if ($env:NUGET_PACKAGES) { throw 'NUGET_PACKAGES was not restored.' }
    } finally { Pop-Location }
    Write-Host 'PASS: PowerShell-relative paths, NuGet override and configured global packages folder'
} finally {
    $env:NUGET_PACKAGES = $previousNuget
    $env:CARGO_TARGET_DIR = $previousTarget
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = $previousTelemetry
    Remove-Variable sharpiteBuildPathTest -Scope Global -ErrorAction SilentlyContinue
}
