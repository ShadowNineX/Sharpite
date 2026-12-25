param(
    [string]$Cli = (Join-Path $PSScriptRoot '../src/Sharpite.Cli/bin/Debug/net11.0/Sharpite.Cli.dll')
)
$ErrorActionPreference = 'Stop'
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
function Check-Png([byte[]]$bytes, [int]$size) {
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
Write-Host "Icon checks passed: $work"
