#Requires -Version 7.3
[CmdletBinding()]
param(
    [ValidateSet('x86','x64','arm64')] [Parameter(Mandatory)] [string] $Architecture,
    [string] $PackageCache,
    [string] $NativeLinker
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Windows Native AOT artifact qualification requires Windows.' }
if (!$PackageCache) {
    $PackageCache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES }
        else { Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)) '.nuget/packages' }
}
$offlineSource = (Resolve-Path -LiteralPath $PackageCache).ProviderPath
if ($offlineSource -notmatch '^[A-Za-z]:[\\/]' -or !(Test-Path -LiteralPath $offlineSource -PathType Container) -or
    [IO.DriveInfo]::new([IO.Path]::GetPathRoot($offlineSource)).DriveType -ne [IO.DriveType]::Fixed) {
    throw 'The offline NuGet cache must be a local directory.'
}

function Read-MachineImports([Reflection.PortableExecutable.PEReader] $Image,
    [Reflection.PortableExecutable.DirectoryEntry] $Table, [bool] $Delay) {
    if ($Table.RelativeVirtualAddress -eq 0 -and $Table.Size -eq 0) { return }
    $words = if ($Delay) { 8 } else { 5 }
    $rowSize = $words * 4
    if ($Table.Size -lt $rowSize -or $Table.Size -gt 262144) { throw 'Invalid PE import table size.' }
    $reader = $Image.GetSectionData($Table.RelativeVirtualAddress).GetReader(0, $Table.Size)
    while ($reader.RemainingBytes -ge $rowSize) {
        $row = for ($column = 0; $column -lt $words; $column++) { $reader.ReadUInt32() }
        if (!($row | Where-Object { $_ -ne 0 })) { return }
        if ($Delay -and $row[0] -ne 1) { throw 'Unexpected PE delay import addressing.' }
        $nameRva = if ($Delay) { $row[1] } else { $row[3] }
        $section = $Image.GetSectionData([int]$nameRva)
        $length = [Math]::Min(256, $section.Length)
        $readerForName = $section.GetReader(0, $length)
        $bytes = $readerForName.ReadBytes($length)
        $end = [Array]::IndexOf($bytes, [byte]0)
        if ($end -lt 1) { throw 'Invalid PE import name.' }
        [Text.Encoding]::ASCII.GetString($bytes, 0, $end).ToLowerInvariant()
    }
    throw 'The PE import table is unterminated.'
}

function Find-ResourceEntry([byte[]] $Bytes, [int] $Offset, [int] $Id, [bool] $IsDirectory) {
    if ($Offset -lt 0 -or $Offset + 16 -gt $Bytes.Length) { throw 'Invalid PE resource directory.' }
    $named = [BitConverter]::ToUInt16($Bytes, $Offset + 12)
    $count = [BitConverter]::ToUInt16($Bytes, $Offset + 14)
    $first = $Offset + 16 + 8 * [int]$named
    if ($first + 8 * [int]$count -gt $Bytes.Length) { throw 'Invalid PE resource entry count.' }
    if ($Id -eq -1 -and ($named -ne 0 -or $count -ne 1)) { throw 'Expected a single manifest language.' }
    for ($index = 0; $index -lt $count; $index++) {
        $entry = $first + 8 * $index
        if ($Id -ne -1 -and [BitConverter]::ToUInt32($Bytes, $entry) -ne $Id) { continue }
        $value = [BitConverter]::ToUInt32($Bytes, $entry + 4)
        if ((($value -band 0x80000000u) -ne 0) -ne $IsDirectory) { throw 'Unexpected PE resource entry kind.' }
        return [int]($value -band 0x7fffffffu)
    }
    throw "Missing PE resource entry $Id."
}

function Assert-BrokerManifest([Reflection.PortableExecutable.PEReader] $Image) {
    $table = $Image.PEHeaders.PEHeader.ResourceTableDirectory
    if ($table.Size -lt 16 -or $table.Size -gt 1048576) { throw 'Invalid PE resource table size.' }
    $reader = $Image.GetSectionData($table.RelativeVirtualAddress).GetReader(0, $table.Size)
    $resources = $reader.ReadBytes($table.Size)
    $type = Find-ResourceEntry $resources 0 24 $true # RT_MANIFEST
    $name = Find-ResourceEntry $resources $type 1 $true # CREATEPROCESS_MANIFEST_RESOURCE_ID
    $entry = Find-ResourceEntry $resources $name -1 $false
    if ($entry + 16 -gt $resources.Length) { throw 'Invalid PE manifest data entry.' }
    $rva = [BitConverter]::ToInt32($resources, $entry)
    $size = [BitConverter]::ToInt32($resources, $entry + 4)
    if ($size -le 0 -or $size -gt 65536) { throw 'Invalid embedded manifest size.' }
    $manifestReader = $Image.GetSectionData($rva).GetReader(0, $size)
    $stream = [IO.MemoryStream]::new($manifestReader.ReadBytes($size), $false)
    try {
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $xmlReader = [Xml.XmlReader]::Create($stream, $settings)
        try {
            $manifest = [Xml.XmlDocument]::new()
            $manifest.Load($xmlReader)
            $levels = $manifest.SelectNodes("//*[local-name()='requestedExecutionLevel' and namespace-uri()='urn:schemas-microsoft-com:asm.v3']")
            if ($levels.Count -ne 1 -or $levels[0].GetAttribute('level') -cne 'asInvoker' -or
                $levels[0].GetAttribute('uiAccess') -cne 'false') {
                throw 'Expected the broker to use asInvoker without UIAccess.'
            }
        } finally { $xmlReader.Dispose() }
    } finally { $stream.Dispose() }
}

function Assert-UnprovisionedExit([string] $Executable, [string[]] $Arguments, [int] $Expected) {
    $options = @{FilePath=$Executable; WorkingDirectory=(Split-Path -Parent $Executable); PassThru=$true; WindowStyle='Hidden'}
    if ($Arguments.Count) { $options.ArgumentList = $Arguments }
    $process = Start-Process @options
    try {
        if (!$process.WaitForExit(15000)) {
            $process.Kill()
            throw 'The unprovisioned broker did not exit promptly.'
        }
        if ($process.ExitCode -ne $Expected) { throw "Expected broker exit $Expected, received $($process.ExitCode)." }
    } finally { $process.Dispose() }
}

$root = (Resolve-Path -LiteralPath "$PSScriptRoot/..").ProviderPath
$scratch = if ($env:CODEX_BUILD_OUT) { $env:CODEX_BUILD_OUT } else { Join-Path $root 'artifacts' }
$rid = "win-$Architecture"
$fixture = Join-Path $scratch "windows-machine-broker-$rid-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $fixture | Out-Null
Write-Output "Broker artifact fixture $fixture"
$output = Join-Path $fixture 'publish'
$project = Join-Path $root 'src/Sharpite.Windows.UpdateBroker/Sharpite.Windows.UpdateBroker.csproj'
$restoreTemp = @{TEMP=$env:TEMP; TMP=$env:TMP}
try {
    $env:TEMP = $fixture
    $env:TMP = $fixture
    $nativeOptions = @(if ($NativeLinker) {
        $linker = Get-Item -LiteralPath $NativeLinker
        if ($linker.PSIsContainer -or $linker.Name -ine 'link.exe') { throw 'Specify an installed MSVC link.exe.' }
        '-p:IlcUseEnvironmentalTools=true'
        "-p:CppLinker=$($linker.FullName)"
    })
    dotnet publish $project -c Release -r $rid --self-contained true -o $output `
        --artifacts-path (Join-Path $fixture 'build') --source $offlineSource -p:NuGetAudit=false `
        --disable-build-servers -m:1 -p:UseSharedCompilation=false @nativeOptions
} finally {
    foreach ($key in $restoreTemp.Keys) { [Environment]::SetEnvironmentVariable($key, $restoreTemp[$key]) }
}

$binaries = @(Get-ChildItem -LiteralPath $output -Recurse -File | Where-Object { $_.Extension -in '.dll','.exe' })
if ($binaries.Count -ne 1 -or $binaries[0].Name -cne 'sharpite-update-broker.exe') {
    throw 'The broker publish must contain one executable and no private DLLs.'
}
$executable = $binaries[0].FullName
$file = [IO.File]::OpenRead($executable)
try {
    $image = [Reflection.PortableExecutable.PEReader]::new($file)
    try {
        $header = $image.PEHeaders.PEHeader
        $expectedMachine = @{x86='I386'; x64='Amd64'; arm64='Arm64'}[$Architecture]
        if (!$header -or $image.PEHeaders.CoffHeader.Machine.ToString() -cne $expectedMachine -or
            $header.Subsystem.ToString() -cne 'WindowsGui' -or $image.PEHeaders.CorHeader) {
            throw "Expected a native Windows GUI PE for $rid."
        }
        $imports = @(Read-MachineImports $image $header.ImportTableDirectory $false)
        $delay = @(Read-MachineImports $image $header.DelayImportTableDirectory $true)
        if (!$imports.Count) { throw 'The broker has no native imports.' }
        $system = @('advapi32.dll','bcrypt.dll','bcryptprimitives.dll','crypt32.dll','iphlpapi.dll','kernel32.dll',
            'kernelbase.dll','ncrypt.dll','normaliz.dll','ntdll.dll','ole32.dll','oleaut32.dll','secur32.dll',
            'ucrtbase.dll','user32.dll','version.dll','ws2_32.dll','api-ms-win-core-synch-l1-2-0.dll',
            'api-ms-win-crt-convert-l1-1-0.dll','api-ms-win-crt-heap-l1-1-0.dll','api-ms-win-crt-locale-l1-1-0.dll',
            'api-ms-win-crt-math-l1-1-0.dll','api-ms-win-crt-runtime-l1-1-0.dll','api-ms-win-crt-stdio-l1-1-0.dll',
            'api-ms-win-crt-string-l1-1-0.dll')
        $unexpected = @($imports + $delay | Where-Object { $_ -cnotin $system })
        if ($unexpected.Count) { throw "Unexpected broker DLL import(s) $($unexpected -join ', ')." }
        Assert-BrokerManifest $image
    } finally { $image.Dispose() }
} finally { $file.Dispose() }

$digest = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Output "PASS: $rid native GUI broker, one executable, asInvoker, no UIAccess, and approved static and delay imports"
Write-Output "Imports: $($imports -join ', ')"
if ($delay.Count) { Write-Output "Delay imports: $($delay -join ', ')" }
Write-Output "SHA-256 $digest  $executable"

$osArchitecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
$runnable = $osArchitecture -ieq $Architecture -or ($osArchitecture -eq 'X64' -and $Architecture -eq 'x86')
$impersonated = [Security.Principal.WindowsIdentity]::GetCurrent($true)
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $elevated = $null -ne $impersonated -or $identity.IsSystem -or [Security.Principal.WindowsPrincipal]::new($identity).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
} finally {
    $identity.Dispose()
    if ($impersonated) { $impersonated.Dispose() }
}
if ($runnable -and !$elevated) {
    $knownFolders = @([Environment]::GetFolderPath('ProgramFiles'), [Environment]::GetFolderPath('ProgramFilesX86'))
    if ($knownFolders | Where-Object { $_ -and $executable.StartsWith($_.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) }) {
        throw 'Unprovisioned entry checks require a scratch path outside Program Files.'
    }
    Assert-UnprovisionedExit $executable @() 50
    Assert-UnprovisionedExit $executable @('--apply') 50
    Assert-UnprovisionedExit $executable @('--verify-policy') 13
    Write-Output "PASS: $rid unprivileged unprovisioned process refuses apply and missing policy"
} else {
    Write-Output "INSPECTED: $rid process checks require a runnable architecture and an unelevated caller"
}
