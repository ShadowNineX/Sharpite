#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PublishedDirectory,
    [string] $MakeAppx
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'MSIX verification requires Windows and MakeAppx from the Windows SDK.' }
if (!$MakeAppx) {
    $MakeAppx = (Get-Command makeappx.exe -CommandType Application -ErrorAction SilentlyContinue).Source
    if (!$MakeAppx) {
        $sdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
        $hostArchitecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
        $MakeAppx = Get-ChildItem "$sdkRoot/10.*/$hostArchitecture/makeappx.exe" |
            Sort-Object { [Version]$_.Directory.Parent.Name } -Descending |
            Select-Object -First 1 -ExpandProperty FullName
    }
    if (!$MakeAppx) { throw 'Pass -MakeAppx with the path to MakeAppx.exe from the Windows SDK.' }
}

function Read-Machine([string] $File) {
    $image = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($File))
    try { return $image.PEHeaders.CoffHeader.Machine } finally { $image.Dispose() }
}

$published = (Resolve-Path -LiteralPath $PublishedDirectory).Path
if (!(Test-Path -LiteralPath "$published/Sharpite.Demo.exe" -PathType Leaf)) {
    throw 'Publish Sharpite.Demo for win-x64 or win-arm64 before running the MSIX check.'
}
$machine = Read-Machine "$published/Sharpite.Demo.exe"
$architecture = switch ($machine) {
    Amd64 { 'x64' }
    Arm64 { 'arm64' }
    default { throw "Unsupported demo executable architecture $machine." }
}
if ((Test-Path -LiteralPath "$published/sharpite_native.dll" -PathType Leaf) -and
    (Read-Machine "$published/sharpite_native.dll") -ne $machine) {
    throw "The published demo includes a native adapter that does not match $architecture."
}
$root = (Resolve-Path "$PSScriptRoot/..").Path
$fixture = Join-Path $root "artifacts/msix-$([Guid]::NewGuid().ToString('N'))"
$stage = Join-Path $fixture 'stage'
New-Item -ItemType Directory -Path "$stage/Assets" | Out-Null
Get-ChildItem -LiteralPath $published | Copy-Item -Destination $stage -Recurse
$manifest = [xml](Get-Content -LiteralPath "$root/samples/Sharpite.Demo/packaging/windows/AppxManifest.xml" -Raw)
$manifest.Package.Identity.ProcessorArchitecture = $architecture
$manifest.Save("$stage/AppxManifest.xml")

Add-Type -AssemblyName System.Drawing.Common
$logo = [Drawing.Image]::FromFile("$root/src/Sharpite.Build/sharpite.png")
try {
    foreach ($asset in @(@('StoreLogo', 50), @('Square150x150Logo', 150), @('Square44x44Logo', 44))) {
        $bitmap = [Drawing.Bitmap]::new($logo, $asset[1], $asset[1])
        try { $bitmap.Save("$stage/Assets/$($asset[0]).png", [Drawing.Imaging.ImageFormat]::Png) }
        finally { $bitmap.Dispose() }
    }
} finally { $logo.Dispose() }

$package = Join-Path $fixture 'Sharpite.Demo.msix'
$PSNativeCommandUseErrorActionPreference = $false
$packOutput = & $MakeAppx pack /no /d $stage /p $package
if ($LASTEXITCODE) { throw ($packOutput -join [Environment]::NewLine) }
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
    foreach ($entry in 'AppxManifest.xml', 'AppxBlockMap.xml', 'Sharpite.Demo.exe', 'Assets/StoreLogo.png',
            'Assets/Square150x150Logo.png', 'Assets/Square44x44Logo.png') {
        if (!$archive.GetEntry($entry).Length) { throw "MSIX is missing $entry." }
    }
    $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
    try { $manifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    $app = $manifest.Package.Applications.Application
    if ($manifest.Package.Identity.ProcessorArchitecture -ne $architecture -or $app.Executable -ne 'Sharpite.Demo.exe' -or
        ($app.Extensions.Extension | Where-Object Category -eq 'windows.protocol').Protocol.Name -ne 'sharpite-demo') {
        throw 'MSIX manifest does not declare the expected architecture, entry point and protocol.'
    }
    $files = ($app.Extensions.Extension | Where-Object Category -eq 'windows.fileTypeAssociation').FileTypeAssociation
    if ($files.Parameters -ne '"%1"' -or $files.SupportedFileTypes.FileType -ne '.spdoc') {
        throw 'MSIX manifest does not pass the associated document as a single argument.'
    }
} finally { $archive.Dispose() }
Write-Host "PASS: verified the unsigned $architecture demo MSIX at $package"
