#Requires -Version 7.3
param(
    [Parameter(Mandatory)] [string] $PublishedDirectory,
    [string] $Executable = 'Sharpite.Demo.exe',
    [string] $ArchiveTool
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Run this NSIS compiler probe on Windows.' }
if (!(Get-Command makensis.exe -CommandType Application -ErrorAction SilentlyContinue)) {
    throw 'Put makensis.exe on PATH before running this probe.'
}
if (!$ArchiveTool) {
    $ArchiveTool = (Get-Command 7z.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (!$ArchiveTool) {
        $installedArchiveTool = Join-Path $env:ProgramFiles '7-Zip/7z.exe'
        if (Test-Path -LiteralPath $installedArchiveTool -PathType Leaf) { $ArchiveTool = $installedArchiveTool }
    }
}
if (!$ArchiveTool -and $env:GITHUB_ACTIONS -ceq 'true') { throw '7z.exe is required for hosted NSIS archive checks.' }

function New-TestBitmap([string] $Path, [int] $Width, [int] $Height, [byte] $Blue) {
    $stride = [int] (4 * [Math]::Ceiling(3 * $Width / 4))
    $pixels = [byte[]]::new($stride * $Height)
    for ($index = 0; $index -lt $pixels.Length; $index += $stride) { $pixels[$index] = $Blue }
    $writer = [IO.BinaryWriter]::new([IO.File]::Create($Path))
    try {
        $writer.Write([uint16] 0x4d42)
        $writer.Write([uint32] (54 + $pixels.Length))
        $writer.Write([uint32] 0)
        $writer.Write([uint32] 54)
        $writer.Write([uint32] 40)
        $writer.Write([int32] $Width)
        $writer.Write([int32] $Height)
        $writer.Write([uint16] 1)
        $writer.Write([uint16] 24)
        $writer.Write([uint32] 0)
        $writer.Write([uint32] $pixels.Length)
        foreach ($index in 1..4) { $writer.Write([uint32] 0) }
        $writer.Write($pixels)
    } finally { $writer.Dispose() }
}

function New-TestIcon([string] $Path, [byte] $Red, [byte] $Green, [byte] $Blue) {
    $writer = [IO.BinaryWriter]::new([IO.File]::Create($Path))
    try {
        # ICONDIR and one 1×1, 32-bit DIB entry.
        $writer.Write([uint16] 0)
        $writer.Write([uint16] 1)
        $writer.Write([uint16] 1)
        $writer.Write([byte[]] @(1, 1, 0, 0))
        $writer.Write([uint16] 1)
        $writer.Write([uint16] 32)
        $writer.Write([uint32] 48)
        $writer.Write([uint32] 22)
        # BITMAPINFOHEADER, one BGRA pixel and its four-byte transparency mask.
        $writer.Write([uint32] 40)
        $writer.Write([int32] 1)
        $writer.Write([int32] 2)
        $writer.Write([uint16] 1)
        $writer.Write([uint16] 32)
        $writer.Write([uint32] 0)
        $writer.Write([uint32] 4)
        foreach ($index in 1..4) { $writer.Write([uint32] 0) }
        $writer.Write([byte[]] @($Blue, $Green, $Red, 255))
        $writer.Write([uint32] 0)
    } finally { $writer.Dispose() }
}

function Confirm-FileBytes([string] $Folder, [string] $Resource, [string] $Source) {
    $expected = (Get-FileHash -LiteralPath $Source -Algorithm SHA256).Hash
    $matches = @(Get-ChildItem -LiteralPath $Folder -Recurse -File -Filter $Resource |
        Where-Object { (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash -eq $expected })
    if (!$matches.Count) { throw "The NSIS package lacks the expected $Resource bytes." }
}

function Confirm-UninstallerHeader([string] $SetupFiles, [string] $Source) {
    $uninstaller = Join-Path $SetupFiles 'uninstall.exe'
    $uninstallerFiles = Join-Path $SetupFiles 'uninstaller-files'
    & $ArchiveTool x -y -bso0 -bsp0 $uninstaller "-o$uninstallerFiles"
    Confirm-FileBytes $uninstallerFiles 'modern-header.bmp' $Source
}

function Confirm-ArchiveMethod([string] $Package, [string] $ExpectedMethod) {
    # The first Method field describes the archive. Individual entries may be stored.
    $listing = & $ArchiveTool l -slt $Package
    $method = $listing | Select-String '^Method = ' | Select-Object -First 1
    if (!$method -or $method.Line -cnotmatch "^Method = $ExpectedMethod$") {
        throw "The NSIS archive $(Split-Path -Leaf $Package) reported '$($method.Line)' instead of '$ExpectedMethod'."
    }
}

$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/nsis-artwork-$([Guid]::NewGuid().ToString('N'))"
$payload = Join-Path $probe 'payload'
$artworkFolder = 'artwork ${NSISDIR}'
$artwork = Join-Path $probe $artworkFolder
New-Item -ItemType Directory -Path $payload, $artwork | Out-Null
# The apphost supplies the target architecture. This compile-only fixture does not run it.
Copy-Item -LiteralPath (Join-Path $PublishedDirectory $Executable) -Destination $payload
$header = Join-Path $artwork 'header.bmp'
$uninstallerHeader = Join-Path $artwork 'uninstaller header.bmp'
$sidebar = Join-Path $artwork 'side bar.bmp'
$license = Join-Path $artwork 'license terms.txt'
$installerIcon = Join-Path $artwork 'installer.ico'
$uninstallerIcon = Join-Path $artwork 'uninstaller.ico'
$hooks = Join-Path $artwork 'installer hooks.nsh'
New-TestBitmap $header 150 57 143
New-TestBitmap $uninstallerHeader 150 57 211
New-TestBitmap $sidebar 164 314 189
New-TestIcon $installerIcon 220 40 40
New-TestIcon $uninstallerIcon 40 80 220
[IO.File]::WriteAllText($license, "Sharpite qualification fixture`nEssai de fenêtre — 日本語`n", [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText($hooks, @'
!macro NSIS_HOOK_PREINSTALL
  DetailPrint "Sharpite qualification hook: preinstall"
!macroend
!macro NSIS_HOOK_POSTINSTALL
  DetailPrint "Sharpite qualification hook: postinstall"
!macroend
!macro NSIS_HOOK_PREUNINSTALL
  DetailPrint "Sharpite qualification hook: preuninstall"
!macroend
!macro NSIS_HOOK_POSTUNINSTALL
  DetailPrint "Sharpite qualification hook: postuninstall"
!macroend
!macro NSIS_HOOK_PREFINISHPAGE
  !define MUI_FINISHPAGE_NOAUTOCLOSE
!macroend
'@, [Text.UTF8Encoding]::new($false))

$build = Join-Path $probe 'cli'
dotnet build "$root/src/Sharpite.Cli/Sharpite.Cli.csproj" -c Release --artifacts-path $build -p:UseSharedCompilation=false -warnaserror -v:q
$cli = Join-Path $build 'bin/Sharpite.Cli/release/Sharpite.Cli.dll'
$manifestFile = Join-Path $probe 'manifest.json'
$manifest = @{
    id = 'org.sharpite.probe.nsis.artwork'
    name = 'Sharpite NSIS Artwork Probe'
    publisher = 'Sharpite Test Publisher'
    version = '1.0.0'
    executable = $Executable
    nsis = @{
        headerImage = Join-Path $artworkFolder 'header.bmp'
        uninstallerHeaderImage = Join-Path $artworkFolder 'uninstaller header.bmp'
        sidebarImage = Join-Path $artworkFolder 'side bar.bmp'
        licenseFile = Join-Path $artworkFolder 'license terms.txt'
        languages = @('English', 'French', 'Japanese')
        displayLanguageSelector = $true
        installerIcon = Join-Path $artworkFolder 'installer.ico'
        uninstallerIcon = Join-Path $artworkFolder 'uninstaller.ico'
        installerHooks = Join-Path $artworkFolder 'installer hooks.nsh'
    }
}
$archiveMethods = [ordered] @{ none = 'Copy'; zlib = 'Deflate'; bzip2 = 'BZip2'; lzma = 'LZMA(:\d+)?' }
foreach ($scope in 'currentUser', 'perMachine', 'both') {
    if ($scope -eq 'both') {
        $manifest.Remove('scope')
        $manifest.nsis.installMode = 'both'
    }
    else {
        $manifest.scope = $scope
    }
    foreach ($compression in $archiveMethods.Keys) {
        $manifest.nsis.compression = $compression
        $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestFile
        $packageName = "$scope-$compression"
        $package = Join-Path $probe "$packageName.exe"
        dotnet $cli bundle nsis --input $payload --manifest $manifestFile --output $package
        if (!(Test-Path -LiteralPath $package -PathType Leaf)) { throw "The $packageName package was not built." }
        if ($ArchiveTool) {
            Confirm-ArchiveMethod $package $archiveMethods[$compression]
            $extracted = Join-Path $probe "$packageName-files"
            & $ArchiveTool x -y -bso0 -bsp0 $package "-o$extracted"
            Confirm-FileBytes $extracted $Executable (Join-Path $payload $Executable)
            if ($compression -eq 'lzma') {
                Confirm-FileBytes $extracted 'modern-header.bmp' $header
                Confirm-FileBytes $extracted 'modern-wizard.bmp' $sidebar
                Confirm-UninstallerHeader $extracted $uninstallerHeader
            }
        }
    }
}

$manifest.nsis.Remove('installMode')
$manifest.nsis.Remove('compression')
$manifest.scope = 'currentUser'
$manifest.nsis.Remove('headerImage')
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestFile
$package = Join-Path $probe 'uninstaller-header-only.exe'
dotnet $cli bundle nsis --input $payload --manifest $manifestFile --output $package
if (!(Test-Path -LiteralPath $package -PathType Leaf)) { throw 'The uninstaller-header-only package was not built.' }
if ($ArchiveTool) {
    $extracted = Join-Path $probe 'uninstaller-header-only-files'
    & $ArchiveTool x -y -bso0 -bsp0 $package "-o$extracted"
    $setupHeaders = @(Get-ChildItem -LiteralPath $extracted -Recurse -File -Filter 'modern-header.bmp')
    if ($setupHeaders.Count -ne 1 -or
        (Get-FileHash -LiteralPath $setupHeaders[0].FullName).Hash -eq (Get-FileHash -LiteralPath $uninstallerHeader).Hash) {
        throw 'Setup did not retain the NSIS default header when only uninstaller artwork was configured.'
    }
    Confirm-UninstallerHeader $extracted $uninstallerHeader
}

$manifest.nsis.Remove('uninstallerHeaderImage')
$manifest.nsis.headerImage = Join-Path $artworkFolder 'header.bmp'
if ($ArchiveTool) {
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestFile
    $package = Join-Path $probe 'inherited-uninstaller-header.exe'
    dotnet $cli bundle nsis --input $payload --manifest $manifestFile --output $package
    $extracted = Join-Path $probe 'inherited-uninstaller-header-files'
    Confirm-ArchiveMethod $package $archiveMethods.lzma
    & $ArchiveTool x -y -bso0 -bsp0 $package "-o$extracted"
    Confirm-UninstallerHeader $extracted $header
}

function Confirm-RejectedImage([string] $File, [string] $Message, [string] $Setting = 'headerImage') {
    $manifest.nsis[$Setting] = $File
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestFile
    $invalid = Join-Path $probe "$File.exe"
    $PSNativeCommandUseErrorActionPreference = $false
    $diagnostic = dotnet $cli bundle nsis --input $payload --manifest $manifestFile --output $invalid 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or !$diagnostic.Contains($Message, [StringComparison]::Ordinal) -or
        (Test-Path -LiteralPath $invalid)) {
        throw "The NSIS builder did not reject $File with the expected diagnostic."
    }
}

Set-Content -LiteralPath (Join-Path $probe 'invalid.bmp') -Value 'Not a bitmap'
Confirm-RejectedImage 'invalid.bmp' 'nsis.uninstallerHeaderImage is not a complete BMP file' 'uninstallerHeaderImage'
$manifest.nsis.Remove('uninstallerHeaderImage')
Confirm-RejectedImage 'invalid.bmp' 'nsis.headerImage is not a complete BMP file'
New-TestBitmap (Join-Path $probe 'wide.bmp') 4097 1 32
Confirm-RejectedImage 'wide.bmp' 'must have BMP dimensions from 1 to 4096 pixels'

Copy-Item -LiteralPath $header -Destination (Join-Path $probe 'large.bmp')
$large = [IO.File]::OpenWrite((Join-Path $probe 'large.bmp'))
try { $large.SetLength(16MB + 1) } finally { $large.Dispose() }
Confirm-RejectedImage 'large.bmp' 'must be a BMP file no larger than 16 MiB'

# Claim a smaller file length and leave one byte of declared pixel data.
Copy-Item -LiteralPath $header -Destination (Join-Path $probe 'truncated.bmp')
$truncated = [IO.BinaryWriter]::new([IO.File]::OpenWrite((Join-Path $probe 'truncated.bmp')))
try {
    $truncated.BaseStream.SetLength(55)
    $truncated.BaseStream.Position = 2
    $truncated.Write([uint32] 55)
    # A zero biSizeImage is valid for an uncompressed BMP.
    $truncated.BaseStream.Position = 34
    $truncated.Write([uint32] 0)
} finally { $truncated.Dispose() }
Confirm-RejectedImage 'truncated.bmp' 'has an incomplete BMP pixel payload'

if ($ArchiveTool) {
    Write-Output 'PASS: NSIS setup archives contain the exact header and sidebar bitmap bytes.'
    Write-Output 'PASS: NSIS uninstall archives contain the exact custom and inherited header bitmap bytes; uninstaller-only artwork preserved the default setup header.'
    Write-Output 'PASS: all 12 NSIS archive methods match the configured compression and their extracted executables match the input SHA-256.'
}
Write-Output 'PASS: fixed-scope and mixed-scope NSIS setups compiled custom artwork, independent setup and uninstall icons, a UTF-8 license and an English/French/Japanese language chooser. Invalid BMP inputs were rejected.'
Write-Output 'PASS: NSIS compiled none, zlib, bzip2 and lzma payload compression for current-user, per-machine and mixed scopes.'
# GitHub Actions uses the last native exit code as the PowerShell step result.
# The final compiler rejection above is expected and has already been checked.
$global:LASTEXITCODE = 0
