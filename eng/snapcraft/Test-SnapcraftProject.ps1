#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$work = Join-Path $root ('artifacts/snapcraft-test-' + [Guid]::NewGuid().ToString('N'))
$generator = Join-Path $PSScriptRoot 'New-SnapcraftProject.ps1'
New-Item -ItemType Directory -Force $work | Out-Null
$icon = Join-Path $work 'icon.png'
Copy-Item -LiteralPath (Join-Path $root 'src/Sharpite.Build/sharpite.png') -Destination $icon
function Write-Elf([string] $Path, [int] $Machine) {
    $bytes = [byte[]]::new(64)
    $bytes[0] = 127; $bytes[1] = 69; $bytes[2] = 76; $bytes[3] = 70
    $bytes[4] = 2; $bytes[5] = 1; $bytes[18] = $Machine
    [IO.File]::WriteAllBytes($Path, $bytes)
}
function Expect-Failure([scriptblock] $Action) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $true }
    if (!$failed) { throw 'Expected staging to reject invalid input.' }
}
foreach ($pair in @(@(62, 'amd64'), @(183, 'arm64'))) {
    $dir = Join-Path $work $pair[1]
    New-Item -ItemType Directory -Force $dir | Out-Null
    foreach ($file in 'Demo', 'libsharpite_native.so', 'libhostfxr.so', 'libhostpolicy.so', 'libcoreclr.so') { Write-Elf (Join-Path $dir $file) $pair[0] }
    [IO.File]::WriteAllText((Join-Path $dir 'Demo.runtimeconfig.json'), '{"runtimeOptions":{"tfm":"net11.0"}}')
    [IO.File]::WriteAllText((Join-Path $dir '.asset'), 'preserved')
    $output = & $generator -Publish $dir -Executable Demo -Name "sharpite-$($pair[1])" -Version '1.2.3' -Title 'Sharpite Test' -Icon $icon -Plug network,home
    $manifest = Get-Content -LiteralPath (Join-Path $output 'snapcraft.yaml') -Raw
    if ($manifest -notmatch "(?m)^  $($pair[1]):$" -or $manifest -notmatch 'base: core24' -or
        $manifest -notmatch 'confinement: strict' -or $manifest -notmatch 'extensions: \[gnome\]' -or
        $manifest -notmatch '(?m)^      - network$' -or $manifest -notmatch 'command: app/Demo') { throw 'Incorrect Snapcraft manifest.' }
    if (!(Test-Path -LiteralPath (Join-Path $output 'payload/app/.asset'))) { throw 'Hidden publish content was lost.' }
    $desktop = Get-Content -LiteralPath (Join-Path $output "payload/usr/share/applications/sharpite-$($pair[1]).desktop") -Raw
    if (!$desktop.Contains('Icon=${SNAP}/usr/share/pixmaps/') -or !$desktop.Contains("Exec=sharpite-$($pair[1])")) { throw 'Incorrect desktop entry.' }
    if ((Get-FileHash -LiteralPath (Join-Path $dir 'Demo')).Hash -ne (Get-FileHash -LiteralPath (Join-Path $output 'payload/app/Demo')).Hash) { throw 'The executable changed while staging.' }
    Expect-Failure { & $generator -Publish $dir -Executable '../Demo' -Name valid -Version 1 -Title Test -Icon $icon }
    Expect-Failure { & $generator -Publish $dir -Executable Demo -Name 'bad/name' -Version 1 -Title Test -Icon $icon }
    Expect-Failure { & $generator -Publish $dir -Executable Demo -Name valid -Version "1'`ninjected" -Title Test -Icon $icon }
    Expect-Failure { & $generator -Publish $dir -Executable Demo -Name valid -Version 1 -Title "Bad`nExec=evil" -Icon $icon }
    Expect-Failure { & $generator -Publish $dir -Executable Demo -Name valid -Version 1 -Title Test -Icon $icon -Plug 'unconfined' }
    $badIcon = Join-Path $work 'bad.png'
    [IO.File]::WriteAllBytes($badIcon, [byte[]](137,80,78,71,13,10,26,10))
    Expect-Failure { & $generator -Publish $dir -Executable Demo -Name valid -Version 1 -Title Test -Icon $badIcon }
    [IO.File]::WriteAllText((Join-Path $dir 'Demo.runtimeconfig.json'), '{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App"}}}')
    Expect-Failure { & $generator -Publish $dir -Executable Demo -Name valid -Version 1 -Title Test -Icon $icon }
    [IO.File]::WriteAllText((Join-Path $dir 'Demo.runtimeconfig.json'), '{"runtimeOptions":{"tfm":"net11.0"}}')
    Write-Elf (Join-Path $dir 'libsharpite_native.so') $(if ($pair[0] -eq 62) { 183 } else { 62 })
    Expect-Failure { & $generator -Publish $dir -Executable Demo -Name valid -Version 1 -Title Test -Icon $icon }
}
Write-Host 'PASS: Snapcraft staging, both ELF architectures, metadata and invalid inputs'
