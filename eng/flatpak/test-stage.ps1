# Narrow staging tests; never installs an app or modifies a Flatpak installation.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$test = Join-Path $root "artifacts/flatpak-test/$([Guid]::NewGuid().ToString('N'))"
$publish = Join-Path $test 'publish'
New-Item -ItemType Directory -Path $publish -Force | Out-Null
$id = 'org.example.FlatpakTest'
$desktop = Join-Path $test 'app.desktop'
$meta = Join-Path $test 'app.metainfo.xml'
$icon = Join-Path $test 'icon.png'
[IO.File]::WriteAllText($desktop, "[Desktop Entry]`nType=Application`nName=Test`nExec=$id`nIcon=$id`n")
[IO.File]::WriteAllText($meta, "<component type=`"desktop-application`"><id>$id</id><name>Test</name><summary>Test app</summary><launchable type=`"desktop-id`">$id.desktop</launchable></component>")
Copy-Item -LiteralPath (Join-Path $root 'src/Sharpite.Build/sharpite.png') -Destination $icon
[byte[]]$elf = @(127,69,76,70,2,1,1,0,0,0,0,0,0,0,0,0,3,0,62,0)
[IO.File]::WriteAllBytes((Join-Path $publish 'App'), $elf)
$stage = Join-Path $PSScriptRoot 'stage.ps1'
$arguments = @{ Publish=$publish; Id=$id; Entry='App'; Arch='x86_64'; Desktop=$desktop; Metainfo=$meta; Icon=$icon }
$out = Join-Path $test 'stage-x64'
& $stage @arguments -Output $out
$manifest = Get-Content -Raw (Join-Path $out "$id.json") | ConvertFrom-Json
if ($manifest.id -cne $id -or $manifest.'runtime-version' -cne '51' -or
    !$manifest.'build-options'.'no-debuginfo' -or $manifest.'build-options'.strip -or
    $manifest.modules[0].'build-commands'[0] -cne 'test "$FLATPAK_ARCH" = x86_64' -or
    $manifest.'finish-args' -contains '--share=network' -or !(Test-Path (Join-Path $out 'publish/App'))) { throw 'Incorrect staged manifest.' }
if ([IO.File]::ReadAllText((Join-Path $out 'launcher')) -cne "#!/bin/sh`nexec /app/lib/$id/App `"`$@`"`n") { throw 'Incorrect launcher.' }
function Expect-Failure([hashtable] $argsForStage, [string] $output) {
    try { & $stage @argsForStage -Output $output; throw 'Expected staging to fail.' }
    catch { if ($_.Exception.Message -eq 'Expected staging to fail.') { throw } }
    if (Test-Path -LiteralPath $output) { throw 'Invalid input created output.' }
}
$invalid = $arguments.Clone(); $invalid.Id = 'org.example.bad;id'
Expect-Failure $invalid (Join-Path $test 'bad-id')
$invalid = $arguments.Clone(); $invalid.Entry = '../App'
Expect-Failure $invalid (Join-Path $test 'bad-entry')
$invalid = $arguments.Clone(); $invalid.Arch = 'aarch64'
Expect-Failure $invalid (Join-Path $test 'bad-arch')
$elf[18] = 183; [IO.File]::WriteAllBytes((Join-Path $publish 'App'), $elf)
$arm = $arguments.Clone(); $arm.Arch = 'aarch64'
& $stage @arm -Output (Join-Path $test 'stage-arm64')
[IO.File]::WriteAllText($desktop, "[Desktop Entry]`nType=Application`nName=Test`nExec=evil`nIcon=$id`n")
Expect-Failure $arm (Join-Path $test 'bad-desktop')
[IO.File]::WriteAllText($desktop, "[Desktop Entry]`nType=Application`nName=Test`nExec=$id`nIcon=$id`n")
[IO.File]::WriteAllText($meta, '<!DOCTYPE component [<!ENTITY x "bad">]><component type="desktop-application"><id>&x;</id></component>')
Expect-Failure $arm (Join-Path $test 'bad-xml')
[IO.File]::WriteAllText($meta, "<component type=`"desktop-application`"><id>$id</id><name>Test</name><summary>Test app</summary><launchable type=`"desktop-id`">$id.desktop</launchable></component>")
[IO.File]::WriteAllBytes($icon, [byte[]](137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,0,0,0,128,0,0,0,128))
Expect-Failure $arm (Join-Path $test 'bad-icon')
Write-Host "Flatpak staging checks passed; fixture artifacts: $test"
