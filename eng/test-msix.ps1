#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PublishedDirectory,
    [string] $MakeAppx,
    [string] $Cli,
    [switch] $NestedEntryPoint
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'MSIX verification requires Windows and MakeAppx from the Windows SDK.' }
if (!$Cli -and !$MakeAppx) {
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
if ($Cli) { $Cli = (Resolve-Path -LiteralPath $Cli).Path }
if ($MakeAppx) { $MakeAppx = (Resolve-Path -LiteralPath $MakeAppx).Path }

function Read-Machine([string] $File) {
    $image = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($File))
    try { return $image.PEHeaders.CoffHeader.Machine } finally { $image.Dispose() }
}

$published = (Resolve-Path -LiteralPath $PublishedDirectory).Path
if (!(Test-Path -LiteralPath "$published/Sharpite.Demo.exe" -PathType Leaf)) {
    throw 'Publish Sharpite.Demo for win-x86, win-x64 or win-arm64 before running the MSIX check.'
}
$machine = Read-Machine "$published/Sharpite.Demo.exe"
$architecture = switch ($machine) {
    I386 { 'x86' }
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
$relativeExecutable = 'Sharpite.Demo.exe'
if ($NestedEntryPoint) {
    $relativeExecutable = 'app\bin\Sharpite.Demo.exe'
    New-Item -ItemType Directory -Path "$stage/app/bin" | Out-Null
    Move-Item -LiteralPath "$stage/Sharpite.Demo.exe" -Destination (Join-Path $stage $relativeExecutable)
    $manifest.Package.Applications.Application.Executable = $relativeExecutable
}
$manifestPath = if ($Cli) { "$fixture/AuthoredManifest.xml" } else { "$stage/AppxManifest.xml" }
$manifest.Save($manifestPath)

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

function Invoke-SharpiteMsix([string] $Manifest, [string] $Output) {
    $savedPath = $env:PATH
    try {
        if ($MakeAppx) { $env:PATH = "$(Split-Path -Parent $MakeAppx);$savedPath" }
        dotnet $Cli bundle msix --input $stage --manifest $Manifest --output $Output
    } finally { $env:PATH = $savedPath }
}

$packOutput = if ($Cli) { Invoke-SharpiteMsix $manifestPath $package } else { & $MakeAppx pack /no /d $stage /p $package }
if ($LASTEXITCODE) { throw ($packOutput -join [Environment]::NewLine) }

function Confirm-EntryBytes($Archive, [string] $Entry, [string] $File) {
    $entryStream = $Archive.GetEntry($Entry).Open()
    try { $actual = (Get-FileHash -InputStream $entryStream -Algorithm SHA256).Hash }
    finally { $entryStream.Dispose() }
    if ($actual -cne (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash) { throw "MSIX changed $Entry bytes." }
}

$executableEntry = $relativeExecutable.Replace('\', '/')
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
    foreach ($entry in 'AppxManifest.xml', 'AppxBlockMap.xml', $executableEntry, 'Assets/StoreLogo.png',
            'Assets/Square150x150Logo.png', 'Assets/Square44x44Logo.png') {
        if (!$archive.GetEntry($entry).Length) { throw "MSIX is missing $entry." }
    }
    if ($archive.GetEntry('AppxSignature.p7x')) { throw 'Expected an unsigned MSIX.' }
    if ($Cli) { Confirm-EntryBytes $archive 'AppxManifest.xml' $manifestPath }
    Confirm-EntryBytes $archive $executableEntry "$published/Sharpite.Demo.exe"
    foreach ($entry in 'Assets/StoreLogo.png', 'Assets/Square150x150Logo.png', 'Assets/Square44x44Logo.png') {
        Confirm-EntryBytes $archive $entry (Join-Path $stage $entry)
    }
    if (Test-Path -LiteralPath "$published/sharpite_native.dll" -PathType Leaf) {
        Confirm-EntryBytes $archive 'sharpite_native.dll' "$published/sharpite_native.dll"
    }
    $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
    try { $manifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    $app = $manifest.Package.Applications.Application
    if ($manifest.Package.Identity.ProcessorArchitecture -ne $architecture -or $app.Executable -ne $relativeExecutable -or
        ($app.Extensions.Extension | Where-Object Category -eq 'windows.protocol').Protocol.Name -ne 'sharpite-demo') {
        throw 'MSIX manifest does not declare the expected architecture, entry point and protocol.'
    }
    $files = ($app.Extensions.Extension | Where-Object Category -eq 'windows.fileTypeAssociation').FileTypeAssociation
    if ($files.Parameters -ne '"%1"' -or $files.SupportedFileTypes.FileType -ne '.spdoc') {
        throw 'MSIX manifest does not pass the associated document as a single argument.'
    }
} finally { $archive.Dispose() }

if ($Cli) {
    function Confirm-Rejection([string] $Name, [string] $Manifest, [string] $Diagnostic) {
        $target = Join-Path $fixture "$Name.msix"
        $failure = Invoke-SharpiteMsix $Manifest $target 2>&1 | Out-String
        if ($LASTEXITCODE -eq 0 -or $failure -notmatch $Diagnostic -or (Test-Path -LiteralPath $target) -or
            (Get-ChildItem -LiteralPath $fixture -Filter '.sharpite-*.msix' -Force)) {
            throw "MSIX did not refuse $Name cleanly: $failure"
        }
    }

    $originalHash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
    $duplicate = Invoke-SharpiteMsix $manifestPath $package 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or $duplicate -notmatch 'Package already exists' -or
        (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -cne $originalHash) {
        throw 'MSIX did not preserve the existing output.'
    }

    $invalid = Join-Path $fixture 'InvalidManifest.xml'
    $edited = [xml](Get-Content -LiteralPath $manifestPath -Raw)
    $edited.Package.Identity.ProcessorArchitecture = if ($architecture -eq 'x86') { 'x64' } else { 'x86' }
    $edited.Save($invalid)
    Confirm-Rejection 'wrong-architecture' $invalid 'does not match Application Executable'
    $edited.Package.Identity.ProcessorArchitecture = $architecture
    $edited.Package.Applications.Application.Executable = '..\Sharpite.Demo.exe'
    $edited.Save($invalid)
    Confirm-Rejection 'traversal' $invalid 'publish-relative Windows executable'
    $edited.Package.Applications.Application.Executable = 'missing.exe'
    $edited.Save($invalid)
    Confirm-Rejection 'missing-executable' $invalid 'Application Executable .* was not found'
    $edited.Package.Applications.Application.Executable = $relativeExecutable
    $invalidElement = $edited.CreateElement('UnknownFixtureElement', $edited.Package.NamespaceURI)
    [void]$edited.Package.AppendChild($invalidElement)
    $edited.Save($invalid)
    Confirm-Rejection 'sdk-validation' $invalid 'MakeAppx'
    Set-Content -LiteralPath $invalid -Value '<!DOCTYPE Package []><Package />'
    Confirm-Rejection 'document-type' $invalid 'DTD'

    $embedded = Join-Path $stage 'AppxManifest.xml'
    Copy-Item -LiteralPath $manifestPath -Destination $embedded
    Confirm-Rejection 'manifest-collision' $manifestPath 'different AppxManifest.xml'
    $savedTmp, $savedTemp = $env:TMP, $env:TEMP
    $temporary = New-Item -ItemType Directory -Path "$stage/temporary"
    $junction = New-Item -ItemType Junction -Path "$fixture/ta" -Target $temporary.FullName
    try {
        $env:TMP = $env:TEMP = $junction.FullName
        Confirm-Rejection 'staging-overlap' $embedded 'outside the input directory'
    } finally {
        $env:TMP, $env:TEMP = $savedTmp, $savedTemp
        [IO.Directory]::Delete($junction.FullName)
    }
    $aliasPath = Join-Path $stage 'APPXMANIFEST.XML'
    $embeddedPackage = Join-Path $fixture 'Embedded.msix'
    $packOutput = Invoke-SharpiteMsix $aliasPath $embeddedPackage
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $embeddedPackage -PathType Leaf)) { throw ($packOutput -join [Environment]::NewLine) }
    Write-Host "PASS: MSIX CLI preserved the existing archive, rejected invalid input and accepted the selected staged manifest"
}
Write-Host "PASS: verified the unsigned $architecture demo MSIX at $package"
$global:LASTEXITCODE = 0
