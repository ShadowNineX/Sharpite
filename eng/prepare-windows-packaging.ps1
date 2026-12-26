#Requires -Version 7.3
param([string] $DotnetX64 = $env:DOTNET_ROOT_X64)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows') {
    throw 'Windows packaging tools may only be prepared on an authorized GitHub-hosted Windows CI runner.'
}
if (!$env:GITHUB_PATH -or !$env:GITHUB_ENV) { throw 'GitHub Actions environment files are required.' }
if (!$DotnetX64) { $DotnetX64 = $env:DOTNET_ROOT }
if (!$DotnetX64) { throw 'Set DOTNET_ROOT_X64 to the x64 .NET installation containing SDK 11 and runtime 8.' }
$dotnet = Join-Path $DotnetX64 'dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw 'The x64 dotnet.exe was not found.' }
# Confirm the executable itself is x64 even on ARM64 runners.
$stream = [IO.File]::OpenRead($dotnet)
try {
    $reader = [IO.BinaryReader]::new($stream)
    if ($reader.ReadUInt16() -ne 0x5a4d) { throw 'dotnet.exe is not a PE executable.' }
    $stream.Position = 0x3c
    $offset = $reader.ReadInt32()
    if ($offset -lt 0 -or $offset -gt $stream.Length - 6) { throw 'Invalid dotnet.exe PE header.' }
    $stream.Position = $offset
    if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) { throw 'The selected dotnet.exe is not x64.' }
} finally { $stream.Dispose() }
$runtimes = & $dotnet --list-runtimes
if ($LASTEXITCODE -ne 0 -or !($runtimes -match '^Microsoft\.NETCore\.App 8\.')) {
    throw 'The selected x64 .NET installation needs Microsoft.NETCore.App 8.x.'
}
$sdks = & $dotnet --list-sdks
if ($LASTEXITCODE -ne 0 -or !($sdks -match '^11\.0\.')) { throw 'The selected x64 .NET installation needs the .NET 11 SDK.' }

$root = (Resolve-Path "$PSScriptRoot/..").Path
$tools = Join-Path $root ('artifacts/windows-packaging-tools-' + [Guid]::NewGuid().ToString('N'))
$feed = Join-Path $tools 'feed'
$wix = Join-Path $tools 'wix'
$nsis = Join-Path $tools 'nsis'
New-Item -ItemType Directory -Path $feed, $wix, $nsis -Force | Out-Null
$env:NUGET_PACKAGES = Join-Path $tools 'nuget-cache'
$env:DOTNET_CLI_HOME = Join-Path $tools 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_ROOT_X64 = [IO.Path]::GetFullPath($DotnetX64)

function Download-Verified([string] $Url, [string] $Destination, [string] $Sha256) {
    Invoke-WebRequest -Uri $Url -OutFile $Destination -TimeoutSec 45
    if ((Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -cne $Sha256.ToUpperInvariant()) {
        throw "SHA-256 mismatch for $([IO.Path]::GetFileName($Destination))."
    }
}
# Official NuGet package, pinned to WiX 5.0.2 (MS-RL); never install WiX 6+ or accept an EULA.
$wixPackage = Join-Path $feed 'wix.5.0.2.nupkg'
Download-Verified 'https://api.nuget.org/v3-flatcontainer/wix/5.0.2/wix.5.0.2.nupkg' $wixPackage 'f30ef0c74e2a986126539c5780be93ac24e8136eaf723b1937b26272703ae173'
# NSIS project archive and its published SourceForge SHA-256.
$nsisZip = Join-Path $tools 'nsis-3.13.zip'
$verified = $false
foreach ($mirror in 'pilotfiber', 'netix', 'phoenixnap', 'master') {
    try {
        Download-Verified "https://$mirror.dl.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip" $nsisZip 'ba63dffc4410ee89193e1cb5a41989991bd77c61068da17e3156d136b7b0b3d8'
        $verified = $true
        break
    } catch {
        Write-Warning "SourceForge mirror $mirror did not deliver the pinned NSIS archive."
    }
}
if (!$verified) { throw 'No SourceForge mirror returned the verified NSIS 3.13 ZIP.' }
Expand-Archive -LiteralPath $nsisZip -DestinationPath $nsis
$nsisRoot = Join-Path $nsis 'nsis-3.13'
$compiler = Join-Path $nsisRoot 'bin/makensis.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'The verified NSIS archive is missing makensis.exe.' }
$config = Join-Path $tools 'NuGet.Config'
$escapedFeed = [Security.SecurityElement]::Escape($feed)
[IO.File]::WriteAllText($config, "<configuration><packageSources><clear/><add key=`"verified`" value=`"$escapedFeed`"/></packageSources></configuration>")
& $dotnet tool install wix --version 5.0.2 --tool-path $wix --configfile $config --arch x64 --no-http-cache
if ($LASTEXITCODE -ne 0) { throw 'WiX tool installation failed.' }
$wixExe = Join-Path $wix 'wix.exe'
if (!(Test-Path -LiteralPath $wixExe -PathType Leaf)) { throw 'WiX tool executable is missing.' }
$wixVersion = & $wixExe --version
if ($LASTEXITCODE -ne 0 -or $wixVersion -notmatch '^5\.0\.2(?:\+|$)') { throw 'The verified WiX tool did not run as version 5.0.2.' }
$nsisVersion = & $compiler /VERSION
if ($LASTEXITCODE -ne 0 -or $nsisVersion -notmatch '^v?3\.13(?:\s|$)') { throw 'The verified NSIS compiler did not run as version 3.13.' }
$env:NSISDIR = $nsisRoot
$env:PATH = "$wix;$([IO.Path]::GetDirectoryName($compiler));$env:PATH"
@($wix, [IO.Path]::GetDirectoryName($compiler)) | Add-Content -LiteralPath $env:GITHUB_PATH -Encoding utf8
@("DOTNET_ROOT_X64=$env:DOTNET_ROOT_X64", "NSISDIR=$nsisRoot") | Add-Content -LiteralPath $env:GITHUB_ENV -Encoding utf8
Write-Host "Prepared verified WiX $wixVersion and NSIS $nsisVersion under $tools"
