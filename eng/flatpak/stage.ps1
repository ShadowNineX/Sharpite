# Stage a local-only flatpak-builder manifest for a self-contained Linux publish.
param(
    [Parameter(Mandatory)][string] $Publish,
    [Parameter(Mandatory)][string] $Id,
    [Parameter(Mandatory)][string] $Entry,
    [Parameter(Mandatory)][ValidateSet('x86_64', 'aarch64')][string] $Arch,
    [Parameter(Mandatory)][string] $Desktop,
    [Parameter(Mandatory)][string] $Metainfo,
    [Parameter(Mandatory)][string] $Icon,
    [Parameter(Mandatory)][string] $Output
)
$ErrorActionPreference = 'Stop'
if ($Id.Length -gt 255 -or $Id -cnotmatch '^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*){2,}$') { throw 'Use a reverse-DNS app ID with at least three ASCII components.' }
if ($Entry.Length -gt 128 -or $Entry -cnotmatch '^[A-Za-z0-9_][A-Za-z0-9_.-]*$') { throw 'Entry must be a simple executable filename.' }
$source = (Resolve-Path -LiteralPath $Publish).Path
if (!(Test-Path -LiteralPath $source -PathType Container)) { throw 'Publish must be a directory.' }
$destination = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $destination) { throw 'Output must not already exist.' }
$compare = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
$sourcePrefix = $source.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
$destinationPrefix = $destination.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if ($destination.StartsWith($sourcePrefix, $compare) -or $source.StartsWith($destinationPrefix, $compare)) { throw 'Output and publish directories must not contain one another.' }
$items = @((Get-Item -LiteralPath $source -Force)) + @(Get-ChildItem -LiteralPath $source -Force -Recurse)
if (@($items | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'Publish must not contain symbolic links or reparse points.' }
$binary = Join-Path $source $Entry
if (!(Test-Path -LiteralPath $binary -PathType Leaf)) { throw 'Entry is missing from the publish root.' }
$stream = [IO.File]::OpenRead($binary)
try { $header = [byte[]]::new(20); if ($stream.Read($header, 0, 20) -ne 20) { throw 'Entry is not a Linux ELF executable.' } }
finally { $stream.Dispose() }
$machine = if ($Arch -eq 'x86_64') { 62 } else { 183 }
if ($header[0] -ne 127 -or $header[1] -ne 69 -or $header[2] -ne 76 -or $header[3] -ne 70 -or
    $header[4] -ne 2 -or $header[5] -ne 1 -or $header[18] -ne $machine -or $header[19] -ne 0) {
    throw 'Entry must be a little-endian 64-bit ELF for the requested architecture.'
}
$desktopPath = (Resolve-Path -LiteralPath $Desktop).Path
$metaPath = (Resolve-Path -LiteralPath $Metainfo).Path
$iconPath = (Resolve-Path -LiteralPath $Icon).Path
$fields = @{}
$group = $false
foreach ($line in [IO.File]::ReadAllLines($desktopPath)) {
    $line = $line.Trim()
    if (!$line -or $line.StartsWith('#')) { continue }
    if ($line.StartsWith('[') -and $line.EndsWith(']')) {
        if ($group -or $line -cne '[Desktop Entry]') { throw 'Desktop file must contain only one Desktop Entry group.' }
        $group = $true; continue
    }
    if (!$group -or $line -notmatch '^([^=]+)=(.*)$') { throw 'Invalid desktop entry.' }
    $key = $Matches[1]; $value = $Matches[2]
    if ($fields.ContainsKey($key)) { throw "Duplicate desktop entry key: $key" }
    $fields[$key] = $value
}
if (!$group -or $fields['Type'] -cne 'Application' -or $fields['Exec'] -cne $Id -or
    $fields['Icon'] -cne $Id -or [string]::IsNullOrWhiteSpace($fields['Name']) -or
    ($fields.ContainsKey('Terminal') -and $fields['Terminal'] -cne 'false')) {
    throw 'Desktop entry requires Type=Application, Name, and Exec and Icon matching the app ID; Terminal must be false.'
}
$settings = [Xml.XmlReaderSettings]::new()
$settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
$settings.XmlResolver = $null
$reader = [Xml.XmlReader]::Create($metaPath, $settings)
try { $xml = [Xml.XmlDocument]::new(); $xml.XmlResolver = $null; $xml.Load($reader) } finally { $reader.Dispose() }
$component = $xml.DocumentElement
if ($component.LocalName -cne 'component' -or $component.GetAttribute('type') -cne 'desktop-application' -or
    @($component.SelectNodes('./id')).Count -ne 1 -or $component.SelectSingleNode('./id').InnerText -cne $Id -or
    @($component.SelectNodes("./launchable[@type='desktop-id']")).Count -ne 1 -or
    $component.SelectSingleNode("./launchable[@type='desktop-id']").InnerText -cne "$Id.desktop" -or
    !$component.SelectSingleNode('./name') -or !$component.SelectSingleNode('./summary')) {
    throw 'MetaInfo requires matching component id and desktop-id launchable, name and summary.'
}
$iconFile = Get-Item -LiteralPath $iconPath
if ($iconFile.Length -gt 8MB) { throw 'Icon PNG is too large.' }
$iconBytes = [IO.File]::ReadAllBytes($iconPath)
if ($iconBytes.Length -lt 24 -or [Convert]::ToHexString($iconBytes[0..7]) -ne '89504E470D0A1A0A' -or
    [Text.Encoding]::ASCII.GetString($iconBytes, 12, 4) -cne 'IHDR') { throw 'Icon must be a PNG with an IHDR.' }
$width = [int64]$iconBytes[16] * 16777216 + [int64]$iconBytes[17] * 65536 + [int64]$iconBytes[18] * 256 + $iconBytes[19]
$height = [int64]$iconBytes[20] * 16777216 + [int64]$iconBytes[21] * 65536 + [int64]$iconBytes[22] * 256 + $iconBytes[23]
if ($width -ne $height -or $width -notin @(128, 256, 512)) { throw 'Icon must be a square 128, 256 or 512 pixel PNG.' }
$offset = 8; $sawHeader = $false; $sawData = $false; $sawEnd = $false
while ($offset + 12 -le $iconBytes.Length) {
    $length = [int64]$iconBytes[$offset] * 16777216 + [int64]$iconBytes[$offset + 1] * 65536 + [int64]$iconBytes[$offset + 2] * 256 + $iconBytes[$offset + 3]
    if ($length -gt $iconBytes.Length - $offset - 12) { throw 'Truncated PNG chunk.' }
    $kind = [Text.Encoding]::ASCII.GetString($iconBytes, $offset + 4, 4)
    if (!$sawHeader) { if ($kind -cne 'IHDR' -or $length -ne 13) { throw 'Invalid PNG header.' }; $sawHeader = $true }
    elseif ($kind -ceq 'IHDR') { throw 'Duplicate PNG header.' }
    if ($kind -ceq 'IDAT') { $sawData = $true }
    $offset += [int]$length + 12
    if ($kind -ceq 'IEND') { if ($length -ne 0) { throw 'Invalid PNG end chunk.' }; $sawEnd = $true; break }
}
if (!$sawData -or !$sawEnd -or $offset -ne $iconBytes.Length) { throw 'PNG needs complete image data and an end chunk.' }

# All external strings embedded into shell commands have been restricted above.
New-Item -ItemType Directory -Path $destination | Out-Null
Copy-Item -LiteralPath $source -Destination (Join-Path $destination 'publish') -Recurse -Force
Copy-Item -LiteralPath $desktopPath -Destination (Join-Path $destination 'app.desktop')
Copy-Item -LiteralPath $metaPath -Destination (Join-Path $destination 'app.metainfo.xml')
Copy-Item -LiteralPath $iconPath -Destination (Join-Path $destination 'icon.png')
[IO.File]::WriteAllText((Join-Path $destination 'launcher'), "#!/bin/sh`nexec /app/lib/$Id/$Entry `"`$@`"`n", [Text.UTF8Encoding]::new($false))
$manifest = [ordered]@{
    id = $Id; runtime = 'org.gnome.Platform'; 'runtime-version' = '51'; sdk = 'org.gnome.Sdk'; command = $Id
    'build-options' = @{ strip = $false; 'no-debuginfo' = $true }
    'finish-args' = @('--socket=wayland', '--socket=fallback-x11', '--device=dri', '--share=ipc')
    modules = @([ordered]@{ name = 'app'; buildsystem = 'simple'
        'build-commands' = @("test `"`$FLATPAK_ARCH`" = $Arch", "mkdir -p /app/lib/$Id", "cp -a publish/. /app/lib/$Id/", "chmod 755 /app/lib/$Id/$Entry",
            "install -Dm755 launcher /app/bin/$Id", "install -Dm644 app.desktop /app/share/applications/$Id.desktop",
            "install -Dm644 app.metainfo.xml /app/share/metainfo/$Id.metainfo.xml", "install -Dm644 icon.png /app/share/icons/hicolor/${width}x$width/apps/$Id.png")
        sources = @(@{type='dir'; path='publish'; dest='publish'}, @{type='file'; path='launcher'},
            @{type='file'; path='app.desktop'}, @{type='file'; path='app.metainfo.xml'}, @{type='file'; path='icon.png'})
    })
}
[IO.File]::WriteAllText((Join-Path $destination "$Id.json"), ($manifest | ConvertTo-Json -Depth 20), [Text.UTF8Encoding]::new($false))
Write-Host "Staged local manifest: $(Join-Path $destination "$Id.json")"
