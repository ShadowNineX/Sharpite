#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PublishedDirectory,
    [string] $MakeAppx,
    [string] $Cli,
    [switch] $NestedEntryPoint,
    [switch] $GeneratedMetadata
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'MSIX verification requires Windows and MakeAppx from the Windows SDK.' }
if ($GeneratedMetadata -and !$Cli) { throw 'Pass -Cli to verify the generated MSIX metadata workflow.' }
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
$outputRoot = if ($env:CODEX_BUILD_OUT) { $env:CODEX_BUILD_OUT } else { Join-Path $root 'artifacts' }
$fixture = Join-Path $outputRoot "msix-$([Guid]::NewGuid().ToString('N'))"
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

function Invoke-SharpiteBundle([string[]] $Arguments) {
    $savedPath = $env:PATH
    try {
        if ($MakeAppx) { $env:PATH = "$(Split-Path -Parent $MakeAppx);$savedPath" }
        dotnet $Cli bundle msix @Arguments
    } finally { $env:PATH = $savedPath }
}

function Invoke-SharpiteMsix([string] $Manifest, [string] $Output) {
    Invoke-SharpiteBundle @('--input', $stage, '--manifest', $Manifest, '--output', $Output)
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

if ($GeneratedMetadata) {
    $generatedStage = Join-Path $fixture 'generated staging'
    $artwork = Join-Path $fixture 'metadata artwork'
    New-Item -ItemType Directory -Path "$generatedStage/Assets", $artwork | Out-Null
    Get-ChildItem -LiteralPath $published | Copy-Item -Destination $generatedStage -Recurse
    if ($NestedEntryPoint) {
        New-Item -ItemType Directory -Path "$generatedStage/app/bin" | Out-Null
        Move-Item -LiteralPath "$generatedStage/Sharpite.Demo.exe" -Destination (Join-Path $generatedStage $relativeExecutable)
    }
    Set-Content -LiteralPath "$generatedStage/Assets/Existing.txt" -Value 'Preserved asset'
    Set-Content -LiteralPath "$artwork/wide.svg" -Value '<svg xmlns="http://www.w3.org/2000/svg" width="8" height="4"><rect width="8" height="4" fill="#d42a70"/></svg>'
    $metadata = @{
        identityName = 'Sharpite.MetadataFixture'
        publisher = 'CN=Sharpite Demo'
        version = '1.2.3.4'
        displayName = 'Sharpite & Tools'
        publisherDisplayName = 'Sharpite Fixture'
        description = 'Built from <JSON> & SVG'
        executable = $relativeExecutable.Replace('\', '/').ToUpperInvariant()
        icon = 'metadata artwork/wide.svg'
    }
    $metadataPath = Join-Path $fixture 'Metadata.json'
    $metadata | ConvertTo-Json | Set-Content -LiteralPath $metadataPath
    $generated = Join-Path $fixture "Sharpite.MetadataFixture-1.2.3.4-$architecture.msix"
    Push-Location $fixture
    try { $packOutput = Invoke-SharpiteBundle @('--input', $generatedStage, '--metadata', $metadataPath) }
    finally { Pop-Location }
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $generated -PathType Leaf)) { throw ($packOutput -join [Environment]::NewLine) }
    $archive = [IO.Compression.ZipFile]::OpenRead($generated)
    try {
        if ($archive.GetEntry('AppxSignature.p7x') -or !$archive.GetEntry('AppxBlockMap.xml').Length) {
            throw 'Expected an unsigned generated MSIX and block map.'
        }
        Confirm-EntryBytes $archive $executableEntry "$published/Sharpite.Demo.exe"
        Confirm-EntryBytes $archive 'Assets/Existing.txt' "$generatedStage/Assets/Existing.txt"
        $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
        try { $generatedManifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
        $identity = $generatedManifest.Package.Identity
        $app = $generatedManifest.Package.Applications.Application
        if ($identity.Name -cne $metadata.identityName -or $identity.Publisher -cne $metadata.publisher -or
            $identity.Version -cne $metadata.version -or $identity.ProcessorArchitecture -cne $architecture -or
            $app.Executable -cne $relativeExecutable -or $app.Id -cne 'App' -or
            $app.EntryPoint -cne 'Windows.FullTrustApplication' -or
            $generatedManifest.Package.Properties.DisplayName -cne $metadata.displayName -or
            $generatedManifest.Package.Properties.PublisherDisplayName -cne $metadata.publisherDisplayName -or
            $generatedManifest.Package.Properties.Description -cne $metadata.description -or
            ($generatedManifest.Package.Capabilities.Capability.Name -join ',') -cne 'runFullTrust' -or
            $app.Extensions -or $archive.GetEntry('Assets/FileIcon.png')) {
            throw 'Generated MSIX manifest differs from the metadata, executable or full-trust application policy.'
        }
        $logos = [ordered]@{
            'StoreLogo.png' = @(50, 50, 25)
            'Square44x44Logo.png' = @(44, 44, 22)
            'Square150x150Logo.png' = @(150, 150, 75)
            'Wide310x150Logo.png' = @(310, 150, 7)
            'SplashScreen.png' = @(620, 300, 12)
        }
        foreach ($name in $logos.Keys) {
            $width, $height, $visibleX = $logos[$name]
            $stream = $archive.GetEntry("Assets/$name").Open()
            $memory = [IO.MemoryStream]::new()
            try {
                $stream.CopyTo($memory)
                $memory.Position = 0
                $bitmap = [Drawing.Bitmap]::new($memory)
                try {
                    $visible = $bitmap.GetPixel($visibleX, [int]($height / 2))
                    if ($bitmap.Width -ne $width -or $bitmap.Height -ne $height -or $bitmap.GetPixel(0, 0).A -ne 0 -or
                        $visible.ToArgb() -ne [Drawing.Color]::FromArgb(255, 0xd4, 0x2a, 0x70).ToArgb()) {
                        throw "Generated MSIX $name does not match the dimensions and contain fit."
                    }
                } finally { $bitmap.Dispose() }
            } finally { $memory.Dispose(); $stream.Dispose() }
        }
    } finally { $archive.Dispose() }

    function Confirm-GeneratedRejection([string] $Name, [string] $Diagnostic, [string[]] $Selectors) {
        $target = Join-Path $fixture "$Name.msix"
        $failure = Invoke-SharpiteBundle (@('--input', $generatedStage, '--output', $target) + $Selectors) 2>&1 | Out-String
        if ($LASTEXITCODE -eq 0 -or $failure -notmatch $Diagnostic -or (Test-Path -LiteralPath $target) -or
            (Get-ChildItem -LiteralPath $fixture -Filter '.sharpite-*.msix' -Force)) {
            throw "Generated MSIX did not refuse $Name cleanly: $failure"
        }
    }
    Confirm-GeneratedRejection 'both-selectors' 'exactly one' @('--manifest', $manifestPath, '--metadata', $metadataPath)
    Confirm-GeneratedRejection 'neither-selector' 'exactly one' @()
    $associationPath = Join-Path $fixture 'Associations.json'
    $associationMetadata = $metadata.Clone()
    $longProtocol = 's' * 2048
    $associationMetadata.protocols = @(
        @{ scheme = 'Sharpite-Fixture'; displayName = 'Open & inspect' },
        @{ scheme = $longProtocol }
    )
    $associationMetadata.fileAssociations = @(
        @{ name = 'probe-document'; displayName = 'Custom & document'; extensions = @('SpDoc', 'sp-note') },
        @{ name = 'other-document'; extensions = @('sp-other') }
    )
    $associationMetadata | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $associationPath
    $associated = Join-Path $fixture 'Associated.msix'
    $packOutput = Invoke-SharpiteBundle @('--input', $generatedStage, '--metadata', $associationPath, '--output', $associated)
    if ($LASTEXITCODE) { throw ($packOutput -join [Environment]::NewLine) }
    $archive = [IO.Compression.ZipFile]::OpenRead($associated)
    try {
        $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
        try { $associatedManifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
        $extensions = $associatedManifest.Package.Applications.Application.Extensions.Extension
        $protocols = @($extensions | Where-Object Category -eq 'windows.protocol')
        $fileTypes = @($extensions | Where-Object Category -eq 'windows.fileTypeAssociation')
        if ($protocols.Length -ne 2 -or $fileTypes.Length -ne 2 -or
            $protocols[0].Protocol.Name -cne 'sharpite-fixture' -or $protocols[0].Protocol.DisplayName -cne 'Open & inspect' -or
            $protocols[1].Protocol.Name -cne $longProtocol -or $protocols[1].Protocol.DisplayName -cne $metadata.displayName -or
            $fileTypes[0].FileTypeAssociation.Name -cne 'probe-document' -or
            $fileTypes[0].FileTypeAssociation.DisplayName -cne 'Custom & document' -or
            ($fileTypes[0].FileTypeAssociation.SupportedFileTypes.FileType -join ',') -cne '.spdoc,.sp-note' -or
            $fileTypes[1].FileTypeAssociation.Name -cne 'other-document' -or
            $fileTypes[1].FileTypeAssociation.DisplayName -cne $metadata.displayName -or
            $fileTypes[1].FileTypeAssociation.SupportedFileTypes.FileType -cne '.sp-other' -or
            ($associatedManifest.Package.Capabilities.Capability.Name -join ',') -cne 'runFullTrust') {
            throw 'Generated MSIX did not preserve the association metadata or the existing capability scope.'
        }
        foreach ($protocol in $protocols.Protocol) {
            if ($protocol.Parameters -cne '"%1"') { throw 'Expected a quoted protocol target parameter.' }
        }
        foreach ($fileType in $fileTypes.FileTypeAssociation) {
            if ($fileType.Parameters -cne '"%1"' -or $fileType.Logo -cne 'Assets\FileIcon.png') {
                throw 'Expected a quoted document parameter and generated association artwork.'
            }
        }
        $icon = $archive.GetEntry('Assets/FileIcon.png').Open()
        $appIcon = $archive.GetEntry('Assets/Square44x44Logo.png').Open()
        try {
            if ((Get-FileHash -InputStream $icon).Hash -cne (Get-FileHash -InputStream $appIcon).Hash) {
                throw 'Expected the generated 44px app artwork as the file association icon.'
            }
        } finally { $icon.Dispose(); $appIcon.Dispose() }
    } finally { $archive.Dispose() }

    $invalidMetadata = Join-Path $fixture 'InvalidMetadata.json'
    $tooManyExtensions = @(1..1001 | ForEach-Object { "spdoc$_" })
    foreach ($case in @(
        @('duplicate-scheme', 'unique MSIX protocol schemes', 'protocols', @(@{ scheme = 'Example' }, @{ scheme = 'example' })),
        @('malformed-scheme', 'unique MSIX protocol schemes', 'protocols', @(@{ scheme = 'example:' })),
        @('overlong-scheme', 'unique MSIX protocol schemes', 'protocols', @(@{ scheme = $longProtocol + 's' })),
        @('protocol-label-whitespace', 'without surrounding whitespace', 'protocols', @(@{ scheme = 'example'; displayName = ' Open' })),
        @('duplicate-extension', 'unique MSIX file extensions', 'fileAssociations', @(@{ name = 'doc'; extensions = @('spdoc', 'SpDoc') })),
        @('malformed-extension', 'unique MSIX file extensions', 'fileAssociations', @(@{ name = 'doc'; extensions = @('.spdoc') })),
        @('too-many-extensions', '1 to 1000 unique MSIX file extensions per association', 'fileAssociations', @(@{ name = 'doc'; extensions = $tooManyExtensions })),
        @('file-label-whitespace', 'without surrounding whitespace', 'fileAssociations', @(@{ name = 'doc'; extensions = @('spdoc'); displayName = 'Open ' })),
        @('malformed-association', 'unique lowercase MSIX file association names', 'fileAssociations', @(@{ name = 'Not valid'; extensions = @('spdoc') }))
    )) {
        $invalidAssociation = $metadata.Clone()
        $invalidAssociation[$case[2]] = $case[3]
        $invalidAssociation | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $invalidMetadata
        Confirm-GeneratedRejection $case[0] $case[1] @('--metadata', $invalidMetadata)
    }
    Copy-Item -LiteralPath "$stage/Assets/Square44x44Logo.png" -Destination "$generatedStage/Assets/fileicon.PNG"
    Confirm-GeneratedRejection 'file-icon-collision' 'cannot replace existing artwork' @('--metadata', $associationPath)
    $metadata.version = '1.2.3'
    $metadata | ConvertTo-Json | Set-Content -LiteralPath $invalidMetadata
    Confirm-GeneratedRejection 'invalid-version' 'four-part MSIX Identity Version' @('--metadata', $invalidMetadata)
    Copy-Item -LiteralPath "$stage/Assets/StoreLogo.png" -Destination "$generatedStage/Assets/storelogo.PNG"
    Confirm-GeneratedRejection 'artwork-collision' 'cannot replace existing artwork' @('--metadata', $metadataPath)
    Copy-Item -LiteralPath $manifestPath -Destination "$generatedStage/AppxManifest.xml"
    Confirm-GeneratedRejection 'metadata-manifest-collision' 'cannot replace an existing AppxManifest.xml' @('--metadata', $metadataPath)
    Write-Host "PASS: verified the generated unsigned $architecture MSIX, all logo dimensions, and authoring refusals"
}
Write-Host "PASS: verified the unsigned $architecture demo MSIX at $package"
$global:LASTEXITCODE = 0
