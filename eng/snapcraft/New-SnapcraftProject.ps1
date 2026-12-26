#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Publish,
    [Parameter(Mandatory)][string] $Executable,
    [Parameter(Mandatory)][string] $Name,
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $Title,
    [Parameter(Mandatory)][string] $Icon,
    [ValidateSet('network', 'home', 'network-bind', 'audio-playback', 'audio-record', 'camera', 'removable-media')]
    [string[]] $Plug = @()
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if ($Name -cnotmatch '^[a-z](?:[a-z0-9]|-(?=[a-z0-9])){0,39}$') { throw 'Name must start with a lowercase ASCII letter, use lowercase letters, digits or single hyphens, and contain at most 40 characters.' }
if ($Version -cnotmatch '^[A-Za-z0-9][A-Za-z0-9.+~_-]{0,31}$') { throw 'Version must contain 1 to 32 ASCII version characters and start with a letter or digit.' }
if ($Title -cnotmatch '^[A-Za-z0-9][A-Za-z0-9 ._-]{0,77}$') { throw 'Title must contain 1 to 78 simple ASCII letters, digits, spaces, dots, underscores or hyphens.' }
if ($Executable -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$') { throw 'Executable must be a simple filename.' }
$source = (Resolve-Path -LiteralPath $Publish).Path
if (!(Test-Path -LiteralPath $source -PathType Container)) { throw 'Publish must be a directory.' }
$iconFile = (Resolve-Path -LiteralPath $Icon).Path
if (!(Test-Path -LiteralPath $iconFile -PathType Leaf)) { throw 'Icon must be a PNG file.' }
if ((Get-Item -LiteralPath $iconFile).Length -gt 16MB) { throw 'Icon must fit in 16 MiB.' }
$iconBytes = [IO.File]::ReadAllBytes($iconFile)
if ($iconBytes.Length -lt 45 -or $iconBytes.Length -gt 16777216 -or
    [Convert]::ToHexString([byte[]]$iconBytes[0..15]) -ne '89504E470D0A1A0A0000000D49484452' -or
    [Convert]::ToHexString([byte[]]$iconBytes[($iconBytes.Length - 12)..($iconBytes.Length - 1)]) -ne '0000000049454E44AE426082' -or
    [Convert]::ToHexString([byte[]]$iconBytes[16..19]) -eq '00000000' -or
    [Convert]::ToHexString([byte[]]$iconBytes[20..23]) -eq '00000000') { throw 'Icon must be a complete PNG with nonzero dimensions (at most 16 MiB).' }
if ((Get-Item -LiteralPath $source -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Publish directory cannot be a symbolic link.' }
$items = @(Get-ChildItem -LiteralPath $source -Force -Recurse)
if (@($items | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'Publish must not contain symbolic links or junctions.' }
function Get-ElfMachine([string] $Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing required publish file: $([IO.Path]::GetFileName($Path))" }
    $stream = [IO.File]::OpenRead($Path)
    try { $header = [byte[]]::new(20); if ($stream.Read($header, 0, 20) -ne 20) { throw 'Truncated ELF header.' } }
    finally { $stream.Dispose() }
    if ($header[0] -ne 127 -or $header[1] -ne 69 -or $header[2] -ne 76 -or $header[3] -ne 70 -or $header[4] -ne 2 -or $header[5] -ne 1) { throw "Expected a 64-bit little-endian Linux ELF: $Path" }
    return [int]$header[18] + ([int]$header[19] * 256)
}
$machine = Get-ElfMachine (Join-Path $source $Executable)
$architecture = switch ($machine) { 62 { 'amd64' } 183 { 'arm64' } default { throw 'Only Linux x64 and ARM64 publishes are supported.' } }
foreach ($file in 'libsharpite_native.so', 'libhostfxr.so', 'libhostpolicy.so', 'libcoreclr.so') {
    if ((Get-ElfMachine (Join-Path $source $file)) -ne $machine) { throw "$file does not match the application architecture." }
}
$runtime = Join-Path $source "$Executable.runtimeconfig.json"
if (!(Test-Path -LiteralPath $runtime -PathType Leaf)) { throw 'A non-single-file self-contained publish with an apphost and runtimeconfig.json is required.' }
try { $runtimeConfig = Get-Content -LiteralPath $runtime -Raw | ConvertFrom-Json -AsHashtable } catch { throw 'The runtimeconfig.json is invalid.' }
if (!$runtimeConfig.runtimeOptions -or $runtimeConfig.runtimeOptions.framework -or $runtimeConfig.runtimeOptions.frameworks) { throw 'The runtime configuration must be self-contained.' }
$artifactRoot = Join-Path $root 'artifacts'
if (!(Test-Path -LiteralPath $artifactRoot)) { New-Item -ItemType Directory -Path $artifactRoot | Out-Null }
if ((Get-Item -LiteralPath $artifactRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The artifacts directory cannot be a symbolic link.' }
$relativeArtifacts = [IO.Path]::GetRelativePath($source, $artifactRoot)
if (![IO.Path]::IsPathRooted($relativeArtifacts) -and $relativeArtifacts -ne '..' -and
    !$relativeArtifacts.StartsWith('../') -and !$relativeArtifacts.StartsWith('..\')) {
    throw 'Publish cannot contain the generated artifacts directory.'
}
$project = Join-Path $artifactRoot ("snapcraft-$Name-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $project | Out-Null
$app = Join-Path $project 'payload/app'
$icons = Join-Path $project 'payload/usr/share/pixmaps'
$desktop = Join-Path $project 'payload/usr/share/applications'
New-Item -ItemType Directory -Path $app, $icons, $desktop -Force | Out-Null
foreach ($item in Get-ChildItem -LiteralPath $source -Force) { Copy-Item -LiteralPath $item.FullName -Destination $app -Recurse -Force }
Copy-Item -LiteralPath $iconFile -Destination (Join-Path $icons "$Name.png")
$desktopText = @"
[Desktop Entry]
Type=Application
Name=$Title
Exec=$Name
Icon=`${SNAP}/usr/share/pixmaps/$Name.png
Terminal=false
Categories=Utility;
"@
[IO.File]::WriteAllText((Join-Path $desktop "$Name.desktop"), $desktopText, [Text.UTF8Encoding]::new($false))
$extraPlugs = @($Plug | Select-Object -Unique | ForEach-Object { "      - $_" }) -join "`n"
$plugSection = if ($extraPlugs) { "`n    plugs:`n$extraPlugs" } else { '' }
$yaml = @"
name: $Name
base: core24
version: '$Version'
summary: '$Title'
description: '$Title'
grade: stable
confinement: strict
platforms:
  ${architecture}:
apps:
  ${Name}:
    command: app/$Executable
    desktop: usr/share/applications/$Name.desktop
    extensions: [gnome]$plugSection
parts:
  application:
    plugin: dump
    source: payload
    stage-packages:
      - libicu74
      - libssl3t64
      - libstdc++6
      - zlib1g
    override-build: |
      craftctl default
      chmod 755 "`$CRAFT_PART_INSTALL/app/$Executable"
      if [ -f "`$CRAFT_PART_INSTALL/app/createdump" ]; then chmod 755 "`$CRAFT_PART_INSTALL/app/createdump"; fi
"@
[IO.File]::WriteAllText((Join-Path $project 'snapcraft.yaml'), $yaml, [Text.UTF8Encoding]::new($false))
Write-Output $project
