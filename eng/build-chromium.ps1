#Requires -Version 7.3
param([switch] $Test)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$version = '156.0.35+gee5e2fa+chromium-156.0.8078.149'
$architecture = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture
if ($architecture -ne [System.Runtime.InteropServices.Architecture]::X64) {
    throw 'Sharpite Chromium requires an x64 build process.'
}
if ($IsWindows) {
    $platform = 'windows64'
    $hash = '4220c0606d745d0b1e2f0e268dedb98843137e22466efde4e190094d9ea89699'
    $triple = 'x86_64-pc-windows-msvc'
    $buildDefault = Join-Path $root 'artifacts/cef/build-msvc-x64'
    $output = Join-Path $root 'artifacts/chromium/win-x64'
    $binaries = @('chrome_elf.dll', 'd3dcompiler_47.dll', 'libcef.dll', 'v8_context_snapshot.bin',
        'vk_swiftshader.dll', 'vk_swiftshader_icd.json', 'vulkan-1.dll', 'dxcompiler.dll')
} elseif ($IsLinux) {
    $platform = 'linux64'
    $hash = '97cfc0203daef493db706a177155d45ff086f6f34c6cf7dda9869c11f8cae663'
    $triple = 'x86_64-unknown-linux-gnu'
    $buildDefault = Join-Path $root 'artifacts/cef/build-linux-x64'
    $output = Join-Path $root 'artifacts/chromium/linux-x64'
    $binaries = @('chrome-sandbox', 'libcef.so', 'libvk_swiftshader.so', 'libvulkan.so.1',
        'v8_context_snapshot.bin', 'vk_swiftshader_icd.json')
} else {
    throw 'Sharpite Chromium requires Windows x64 or Linux x64.'
}

$build = if ($env:SHARPITE_CEF_BUILD) { [IO.Path]::GetFullPath($env:SHARPITE_CEF_BUILD) } else { $buildDefault }
$target = if ($env:CARGO_TARGET_DIR) {
    if (![IO.Path]::IsPathFullyQualified($env:CARGO_TARGET_DIR)) { throw 'CARGO_TARGET_DIR must be an absolute path.' }
    [IO.Path]::GetFullPath($env:CARGO_TARGET_DIR)
} else { Join-Path $build 'cargo-target' }
$cache = Join-Path $root 'artifacts/cef'
$archive = Join-Path $cache "$platform.tar.xz"
$distribution = "cef_binary_${version}_${platform}_minimal"
$urlName = $distribution.Replace('+', '%2B')
New-Item -ItemType Directory -Force -Path $cache, $build | Out-Null

if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
    $download = Join-Path $cache ".$platform-$([Guid]::NewGuid().ToString('N')).download"
    Write-Host "Downloading the pinned CEF $platform SDK."
    Invoke-WebRequest -Uri "https://cef-builds.spotifycdn.com/$urlName.tar.xz" -OutFile $download
    if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ine $hash) {
        throw "CEF download failed SHA256 verification: $download"
    }
    Move-Item -LiteralPath $download -Destination $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $hash) {
    throw "Cached CEF archive failed SHA256 verification: $archive"
}

# Extract verified bytes into a fresh directory, avoiding stale or modified SDK files.
$extraction = Join-Path $build "sdk-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $extraction | Out-Null
& tar -xJf $archive -C $extraction
if ($LASTEXITCODE -ne 0) { throw "Could not extract CEF archive ($LASTEXITCODE)." }
$sdk = Join-Path $extraction $distribution
foreach ($directory in 'Release', 'Resources', 'include') {
    if (!(Test-Path -LiteralPath (Join-Path $sdk $directory) -PathType Container)) {
        throw "Verified CEF SDK is missing ${directory}: $sdk"
    }
}
foreach ($file in @('LICENSE.txt', 'CREDITS.html') + $binaries) {
    $path = if ($file -in 'LICENSE.txt', 'CREDITS.html') { Join-Path $sdk $file } else { Join-Path $sdk "Release/$file" }
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Verified CEF SDK is missing $path." }
}
if ($IsWindows -and !(Test-Path -LiteralPath (Join-Path $sdk 'Release/bootstrap.exe') -PathType Leaf)) {
    throw 'Verified CEF SDK is missing Release/bootstrap.exe.'
}

$manifest = Join-Path $root 'rust/chromium/Cargo.toml'
$previousSdk = $env:SHARPITE_CEF_ROOT
$previousTarget = $env:CARGO_TARGET_DIR
$previousFlags = $env:RUSTFLAGS
$previousEncodedFlags = $env:CARGO_ENCODED_RUSTFLAGS
$previousPath = $env:PATH
$previousLibraryPath = $env:LD_LIBRARY_PATH
try {
    $env:SHARPITE_CEF_ROOT = [IO.Path]::GetFullPath($sdk)
    $env:CARGO_TARGET_DIR = [IO.Path]::GetFullPath($target)
    if ($IsWindows) {
        if ($null -ne [Environment]::GetEnvironmentVariable('CARGO_ENCODED_RUSTFLAGS', 'Process')) {
            $prefix = if ($env:CARGO_ENCODED_RUSTFLAGS) { "$($env:CARGO_ENCODED_RUSTFLAGS)`u{1f}" } else { '' }
            $env:CARGO_ENCODED_RUSTFLAGS = "${prefix}-C`u{1f}target-feature=+crt-static"
        } else {
            $env:RUSTFLAGS = "$($env:RUSTFLAGS) -C target-feature=+crt-static".Trim()
        }
        & cargo build --locked --release --manifest-path $manifest --target $triple --lib
    } else {
        & cargo build --locked --release --manifest-path $manifest --target $triple --bin sharpite_browser
    }
    if ($LASTEXITCODE -ne 0) { throw "Chromium Rust build failed ($LASTEXITCODE)." }
    if ($Test) {
        $library = Join-Path $sdk 'Release'
        if ($IsWindows) { $env:PATH = "$library;$previousPath" }
        else { $env:LD_LIBRARY_PATH = if ($previousLibraryPath) { "${library}:$previousLibraryPath" } else { $library } }
        & cargo test --locked --release --manifest-path $manifest --target $triple --lib
    }
} finally {
    $env:PATH = $previousPath
    $env:LD_LIBRARY_PATH = $previousLibraryPath
    $env:SHARPITE_CEF_ROOT = $previousSdk
    $env:CARGO_TARGET_DIR = $previousTarget
    $env:RUSTFLAGS = $previousFlags
    $env:CARGO_ENCODED_RUSTFLAGS = $previousEncodedFlags
}

$release = Join-Path $target "$triple/release"
$hostName = if ($IsWindows) { 'sharpite_browser.dll' } else { 'sharpite_browser' }
$hostBinary = Join-Path $release $hostName
if (!(Test-Path -LiteralPath $hostBinary -PathType Leaf)) { throw "Rust host output is missing: $hostBinary" }
New-Item -ItemType Directory -Force -Path $output | Out-Null
Copy-Item -LiteralPath $hostBinary -Destination (Join-Path $output $hostName) -Force
if ($IsWindows) {
    Copy-Item -LiteralPath (Join-Path $sdk 'Release/bootstrap.exe') -Destination (Join-Path $output 'sharpite_browser.exe') -Force
}
foreach ($file in $binaries) {
    $source = Join-Path $sdk "Release/$file"
    if ($IsLinux -and $file -eq 'libcef.so') {
        $stripped = Join-Path $extraction 'stripped-libcef.so'
        & strip --strip-unneeded -o $stripped $source
        if ($LASTEXITCODE -ne 0) { throw "Could not strip libcef.so ($LASTEXITCODE)." }
        $source = $stripped
    }
    Copy-Item -LiteralPath $source -Destination (Join-Path $output $file) -Force
}
$resources = Join-Path $sdk 'Resources'
foreach ($entry in Get-ChildItem -LiteralPath $resources -Recurse -Force) {
    $relative = [IO.Path]::GetRelativePath($resources, $entry.FullName)
    $destination = Join-Path $output $relative
    if ($entry.PSIsContainer) { New-Item -ItemType Directory -Force -Path $destination | Out-Null }
    else {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
        Copy-Item -LiteralPath $entry.FullName -Destination $destination -Force
    }
}
foreach ($file in 'LICENSE.txt', 'CREDITS.html') {
    Copy-Item -LiteralPath (Join-Path $sdk $file) -Destination (Join-Path $output $file) -Force
}
Copy-Item -LiteralPath (Join-Path $root 'RUST-NOTICES.txt') -Destination $output -Force
if ($IsLinux) {
    foreach ($file in @($hostName) + $binaries) {
        & chmod a+x (Join-Path $output $file)
        if ($LASTEXITCODE -ne 0) { throw "Could not set executable permissions on $file ($LASTEXITCODE)." }
    }
}
Write-Host "Built and staged CEF $platform from verified SDK: $output"
