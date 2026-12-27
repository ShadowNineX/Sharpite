param(
    [string]$Cli = (Join-Path $PSScriptRoot '../src/Sharpite.Cli/bin/Debug/net11.0/Sharpite.Cli.dll')
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Join-Path $PSScriptRoot '..'
$work = Join-Path $root ('artifacts/icon-test-' + [guid]::NewGuid().ToString('N'))
$output = Join-Path $work 'icons'
New-Item -ItemType Directory -Path $work | Out-Null
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
& dotnet $Cli icons (Join-Path $root 'src/Sharpite.Build/sharpite.png') --output $output --name testapp
if ($LASTEXITCODE -ne 0) { throw 'Icon generation failed.' }
function Read-Big32([byte[]]$bytes, [int]$offset) {
    return [int64]$bytes[$offset] * 16777216 + [int64]$bytes[$offset + 1] * 65536 + [int64]$bytes[$offset + 2] * 256 + $bytes[$offset + 3]
}
function Check-Png([byte[]]$bytes, [int]$size, [string]$pixels) {
    if ($bytes.Length -lt 33 -or [Convert]::ToHexString($bytes[0..7]) -ne '89504E470D0A1A0A' -or
        (Read-Big32 $bytes 16) -ne $size -or (Read-Big32 $bytes 20) -ne $size) { throw "Invalid ${size}px PNG." }
    $compressed = [IO.MemoryStream]::new()
    $p = 8
    while ($p -lt $bytes.Length) {
        $length = [int](Read-Big32 $bytes $p)
        $type = [Text.Encoding]::ASCII.GetString($bytes, $p + 4, 4)
        if ($type -eq 'IDAT') { $compressed.Write($bytes, $p + 8, $length) }
        $p += $length + 12
        if ($type -eq 'IEND') { break }
    }
    if ($p -ne $bytes.Length -or $type -ne 'IEND') { throw 'Invalid PNG chunks.' }
    $compressed.Position = 0
    $z = [IO.Compression.ZLibStream]::new($compressed, [IO.Compression.CompressionMode]::Decompress)
    $raw = [IO.MemoryStream]::new()
    $z.CopyTo($raw); $z.Dispose(); $compressed.Dispose()
    if ($raw.Length -ne ($size * 4 + 1) * $size) { throw 'Invalid decompressed PNG size.' }
    if ($pixels -and [Convert]::ToHexString($raw.ToArray()) -cne $pixels) { throw 'Unexpected fitted PNG pixels.' }
    $raw.Dispose()
}
$ico = [IO.File]::ReadAllBytes((Join-Path $output 'icon.ico'))
if ([BitConverter]::ToUInt16($ico, 0) -ne 0 -or [BitConverter]::ToUInt16($ico, 2) -ne 1 -or [BitConverter]::ToUInt16($ico, 4) -ne 7) { throw 'Invalid ICO header.' }
$sizes = @(16, 24, 32, 48, 64, 128, 256)
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $entry = 6 + 16 * $i
    $length = [BitConverter]::ToInt32($ico, $entry + 8); $offset = [BitConverter]::ToInt32($ico, $entry + 12)
    if ($offset -lt 118 -or $length -le 0 -or $offset + $length -gt $ico.Length) { throw 'Invalid ICO entry.' }
    Check-Png $ico[$offset..($offset + $length - 1)] $sizes[$i]
}
$icns = [IO.File]::ReadAllBytes((Join-Path $output 'icon.icns'))
if ([Text.Encoding]::ASCII.GetString($icns, 0, 4) -ne 'icns' -or (Read-Big32 $icns 4) -ne $icns.Length) { throw 'Invalid ICNS header.' }
$expected = @{ icp4=16; icp5=32; icp6=64; ic07=128; ic08=256; ic09=512; ic10=1024; ic11=32; ic12=64; ic13=256; ic14=512 }
$p = 8
while ($p -lt $icns.Length) {
    $type = [Text.Encoding]::ASCII.GetString($icns, $p, 4); $length = [int](Read-Big32 $icns ($p + 4))
    if (!$expected.ContainsKey($type) -or $length -lt 8 -or $p + $length -gt $icns.Length) { throw 'Invalid ICNS entry.' }
    Check-Png $icns[($p + 8)..($p + $length - 1)] $expected[$type]
    $expected.Remove($type); $p += $length
}
if ($expected.Count -ne 0 -or $p -ne $icns.Length) { throw 'Missing ICNS entries.' }
foreach ($size in @(16, 24, 32, 48, 64, 128, 256, 512, 1024)) {
    Check-Png ([IO.File]::ReadAllBytes((Join-Path $output "hicolor/${size}x${size}/apps/testapp.png"))) $size
}
& dotnet $Cli icons (Join-Path $root 'src/Sharpite.Build/sharpite.png') --output $output 2>$null
if ($LASTEXITCODE -eq 0) { throw 'Existing output was accepted.' }
& dotnet $Cli icons (Join-Path $root 'README.md') --output (Join-Path $work 'bad') 2>$null
if ($LASTEXITCODE -eq 0 -or (Test-Path (Join-Path $work 'bad'))) { throw 'Invalid input was accepted.' }

# 4 × 2 RGB input with red, green, blue and yellow columns.
$rectangle = Join-Path $work 'rectangle.png'
[IO.File]::WriteAllBytes($rectangle, [Convert]::FromBase64String(
    'iVBORw0KGgoAAAANSUhEUgAAAAQAAAACCAIAAADwyuo0AAAAFElEQVR4nGP4z8DAAMb//0MZUA4Aep8J984HxOcAAAAASUVORK5CYII='))
$contained = Join-Path $work 'contained'
& dotnet $Cli icons $rectangle --output $contained --fit contain --png 4 -p 7 -p 4
if ($LASTEXITCODE -ne 0 -or ((Get-ChildItem $contained -Name | Sort-Object) -join ',') -cne '4x4.png,7x7.png') {
    throw 'Expected exactly the requested PNG sizes.'
}
$emptyRow = '00' * 17
$colorRow = '00FF0000FF00FF00FF0000FFFFFFFF00FF'
Check-Png ([IO.File]::ReadAllBytes((Join-Path $contained '4x4.png'))) 4 ($emptyRow + $colorRow + $colorRow + $emptyRow)
Check-Png ([IO.File]::ReadAllBytes((Join-Path $contained '7x7.png'))) 7
$covered = Join-Path $work 'covered'
& dotnet $Cli icons $rectangle --output $covered --fit cover --png 2
if ($LASTEXITCODE -ne 0) { throw 'Cover generation failed.' }
Check-Png ([IO.File]::ReadAllBytes((Join-Path $covered '2x2.png'))) 2 ('0000FF00FF0000FFFF' * 2)
& dotnet $Cli icons $rectangle --output (Join-Path $work 'no-fit') --png 2 2>$null
if ($LASTEXITCODE -eq 0 -or (Test-Path (Join-Path $work 'no-fit'))) { throw 'Rectangle was accepted without a fit.' }
& dotnet $Cli icons $rectangle --output (Join-Path $work 'bad-size') --fit cover --png 1025 2>$null
if ($LASTEXITCODE -eq 0 -or (Test-Path (Join-Path $work 'bad-size'))) { throw 'Unsupported PNG size was accepted.' }

$manifestDirectory = Join-Path $work 'icon sources'
New-Item -ItemType Directory -Path $manifestDirectory | Out-Null
$manifest = Join-Path $manifestDirectory 'icons.json'
Set-Content -LiteralPath $manifest -Value '{"default":"../rectangle.png","android_fg":"unused.png"}' -Encoding utf8
$manifestOutput = Join-Path $work 'manifest-icons'
& dotnet $Cli icons $manifest --output $manifestOutput --fit contain --png 4
if ($LASTEXITCODE -ne 0) { throw 'Icon manifest generation failed.' }
Check-Png ([IO.File]::ReadAllBytes((Join-Path $manifestOutput '4x4.png'))) 4 ($emptyRow + $colorRow + $colorRow + $emptyRow)

$defaultManifest = Join-Path $work 'desktop.json'
Copy-Item -LiteralPath (Join-Path $root 'src/Sharpite.Build/sharpite.png') -Destination (Join-Path $work 'default.png')
Set-Content -LiteralPath $defaultManifest -Value '{"default":"default.png"}' -Encoding utf8BOM
$defaultOutput = Join-Path $work 'desktop-manifest'
& dotnet $Cli icons $defaultManifest --output $defaultOutput
if ($LASTEXITCODE -ne 0 -or (Get-FileHash (Join-Path $defaultOutput 'icon.ico')).Hash -cne
    (Get-FileHash (Join-Path $output 'icon.ico')).Hash) { throw 'Manifest ICO did not match direct PNG generation.' }

$namedPng = Join-Path $manifestDirectory 'png-content.json'
Copy-Item -LiteralPath (Join-Path $root 'src/Sharpite.Build/sharpite.png') -Destination $namedPng
$namedPngOutput = Join-Path $work 'named-png'
& dotnet $Cli icons $namedPng --output $namedPngOutput
if ($LASTEXITCODE -ne 0 -or (Get-FileHash (Join-Path $namedPngOutput 'icon.ico')).Hash -cne
    (Get-FileHash (Join-Path $output 'icon.ico')).Hash) { throw 'PNG input with a JSON extension changed behavior.' }

foreach ($invalid in '{', '{}', '{"default":42}', '{"default":" "}', '{"default":"missing.png"}',
    '{"default":"icons.json"}') {
    Set-Content -LiteralPath $manifest -Value $invalid -Encoding utf8
    $invalidOutput = Join-Path $work 'invalid-manifest'
    & dotnet $Cli icons $manifest --output $invalidOutput 2>$null
    if ($LASTEXITCODE -eq 0 -or (Test-Path $invalidOutput)) {
        throw "Invalid manifest was accepted: $invalid"
    }
}

$svg = Join-Path $manifestDirectory 'banner.svg'
Set-Content -LiteralPath $svg -Value @'
<svg xmlns="http://www.w3.org/2000/svg" width="4" height="2" viewBox="0 0 4 2">
  <path fill="#f00" d="M0 0h1v2H0z"/>
  <path fill="#0f0" d="M1 0h1v2H1z"/>
  <path fill="#00f" d="M2 0h1v2H2z"/>
  <path fill="#ff0" d="M3 0h1v2H3z"/>
</svg>
'@ -Encoding utf8
$svgOutput = Join-Path $work 'svg-icons'
& dotnet $Cli icons $svg --output $svgOutput --fit contain --png 4
if ($LASTEXITCODE -ne 0) { throw 'SVG generation failed.' }
Check-Png ([IO.File]::ReadAllBytes((Join-Path $svgOutput '4x4.png'))) 4 ($emptyRow + $colorRow + $colorRow + $emptyRow)

Set-Content -LiteralPath $manifest -Value '{"default":"banner.svg"}' -Encoding utf8
$svgManifestOutput = Join-Path $work 'svg-manifest'
& dotnet $Cli icons $manifest --output $svgManifestOutput --fit cover --png 2
if ($LASTEXITCODE -ne 0) { throw 'SVG manifest generation failed.' }
Check-Png ([IO.File]::ReadAllBytes((Join-Path $svgManifestOutput '2x2.png'))) 2 ('0000FF00FF0000FFFF' * 2)

$blockedOutput = Join-Path $work 'invalid-svg'
& dotnet $Cli icons $svg --output $blockedOutput --png 4 2>$null
if ($LASTEXITCODE -eq 0 -or (Test-Path $blockedOutput)) { throw 'SVG rectangle was accepted without a fit.' }

$square = Join-Path $work 'square.svg'
Set-Content -LiteralPath $square -Value '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><rect width="8" height="16" fill="red"/></svg>' -Encoding utf8
$squareOutput = Join-Path $work 'square-svg-icons'
& dotnet $Cli icons $square --output $squareOutput
if ($LASTEXITCODE -ne 0) { throw 'Default ICO generation from an SVG viewBox failed.' }
$svgIco = [IO.File]::ReadAllBytes((Join-Path $squareOutput 'icon.ico'))
$svgLength = [BitConverter]::ToInt32($svgIco, 14)
$svgOffset = [BitConverter]::ToInt32($svgIco, 18)
Check-Png $svgIco[$svgOffset..($svgOffset + $svgLength - 1)] 16 (('00' + 'FF0000FF' * 8 + '00000000' * 8) * 16)

$external = Join-Path $work 'external.svg'
Set-Content -LiteralPath $external -Value '<svg xmlns="http://www.w3.org/2000/svg"><rect id="paint" width="16" height="16" fill="blue"/></svg>' -Encoding utf8
$externalUri = ([Uri]$external).AbsoluteUri + '#paint'
$foreignCss = Join-Path $work 'external.css'
Set-Content -LiteralPath $foreignCss -Value '.paint { fill: blue; }' -Encoding utf8
$foreignCssUri = ([Uri]$foreignCss).AbsoluteUri
Set-Content -LiteralPath $svg -Value @"
<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 16 16">
  <style>@import url("$foreignCssUri");</style>
  <rect class="paint" width="16" height="16" fill="red"/>
  <use xlink:href="$externalUri"/>
</svg>
"@ -Encoding utf8
$externalOutput = Join-Path $work 'svg-external-resource'
& dotnet $Cli icons $svg --output $externalOutput --png 1
if ($LASTEXITCODE -ne 0) { throw 'SVG generation with a blocked external reference failed.' }
Check-Png ([IO.File]::ReadAllBytes((Join-Path $externalOutput '1x1.png'))) 1 '00FF0000FF'

foreach ($invalidSvg in '<!DOCTYPE svg><svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1 1"/>',
    '<svg xmlns="http://www.w3.org/2000/svg"><rect></svg>', '<xml/>') {
    Set-Content -LiteralPath $svg -Value $invalidSvg -Encoding utf8
    & dotnet $Cli icons $svg --output $blockedOutput --png 4 2>$null
    if ($LASTEXITCODE -eq 0 -or (Test-Path $blockedOutput)) { throw 'Invalid SVG was accepted.' }
}
Write-Host "Icon checks passed: $work"
