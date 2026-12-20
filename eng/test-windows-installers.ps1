#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PublishedDirectory,
    [ValidateSet('currentUser', 'perMachine')] [string] $Scope = 'currentUser',
    [switch] $WithSandbox
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Windows installer verification requires Windows.' }
foreach ($tool in 'makensis.exe', 'wix.exe') {
    if (!(Get-Command $tool -CommandType Application -ErrorAction SilentlyContinue)) {
        throw "Put $tool on PATH before running the installer probe."
    }
}

function Confirm-MsiPackage([string] $File, [string] $Log, [string] $InstallScope) {
    $PSNativeCommandUseErrorActionPreference = $false
    $messages = @(wix.exe msi validate $File 2>&1)
    $exitCode = $LASTEXITCODE
    $messages | Set-Content -LiteralPath $Log -Encoding utf8
    $expected = if ($InstallScope -eq 'currentUser') { @($messages -match 'warning WIX1076: ICE91:') } else { @() }
    if ($expected.Count -gt 0) { Write-Host "WiX reported $($expected.Count) fixed per-user folder warnings. See $Log." }
    $messages | Where-Object { $_ -notin $expected } | Write-Host
    if ($exitCode) { throw "WiX couldn't validate $File. See $Log." }
}

$published = (Resolve-Path -LiteralPath $PublishedDirectory).Path
$executable = 'Sharpite.Demo.exe'
if (!(Test-Path -LiteralPath (Join-Path $published $executable) -PathType Leaf)) {
    throw 'Publish Sharpite.Demo for win-x64 or win-arm64 before running the installer probe.'
}
$root = (Resolve-Path "$PSScriptRoot/..").Path
$nonce = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$fixture = Join-Path $root "artifacts/windows-installer-$($Scope)-$nonce"
$inputDirectory = Join-Path $fixture 'input'
$resultDirectory = Join-Path $fixture 'results'
New-Item -ItemType Directory -Path $inputDirectory, $resultDirectory | Out-Null
$build = Join-Path $fixture 'cli'
dotnet build "$root/src/Sharpite.Cli/Sharpite.Cli.csproj" -c Release -o $build -p:UseSharedCompilation=false -v:q
$cli = Join-Path $build 'Sharpite.Cli.dll'
$payload = Join-Path $fixture 'payload'
New-Item -ItemType Directory -Path $payload | Out-Null
Get-ChildItem -LiteralPath $published | Copy-Item -Destination $payload -Recurse
$oldFile = Join-Path $payload 'only-first-version.txt'
$newFile = Join-Path $payload 'only-second-version.txt'
Set-Content -LiteralPath $oldFile -Value 'first'
$formats = foreach ($format in 'nsis', 'msi') {
    $ext = if ($format -eq 'nsis') { 'exe' } else { 'msi' }
    @{
        format = $format
        id = "org.sharpite.installer.$format.$nonce"
        name = "Sharpite $format installer $nonce"
        publisher = 'Sharpite Test Publisher'
        executable = $executable
        scope = $Scope
        upgradeCode = [Guid]::NewGuid().ToString()
        schemes = @("sharpite-$format-$nonce")
        fileAssociations = @(@{
            name = 'Sharpite installer probe document'
            mimeType = "application/vnd.sharpite.probe-$format-$nonce"
            extensions = @("sp$($format[0])$nonce")
        })
        first = "$format-first.$ext"
        second = "$format-second.$ext"
    }
}

foreach ($phase in @{ key = 'first'; version = '1.0.0' }, @{ key = 'second'; version = '1.1.0' }) {
    if ($phase.key -eq 'second') {
        Remove-Item -LiteralPath $oldFile
        Set-Content -LiteralPath $newFile -Value 'second'
    }
    foreach ($case in $formats) {
        $manifest = $case.Clone()
        $manifest.Remove('format')
        $manifest.Remove('first')
        $manifest.Remove('second')
        $manifest.version = $phase.version
        $manifestPath = Join-Path $fixture "$($case.format)-$($phase.key).json"
        $manifest | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $manifestPath -Encoding utf8
        $output = Join-Path $inputDirectory $case[$phase.key]
        dotnet $cli bundle $case.format --input $payload --manifest $manifestPath --output $output
        if (!(Test-Path -LiteralPath $output -PathType Leaf) -or (Get-Item -LiteralPath $output).Length -lt 1024) {
            throw "Installer output is missing or empty at $output."
        }
        if ($case.format -eq 'msi') {
            Confirm-MsiPackage $output (Join-Path $resultDirectory "$($case.format)-$($phase.key)-validate.log") $Scope
        } else {
            $metadata = [Diagnostics.FileVersionInfo]::GetVersionInfo($output)
            if ($metadata.ProductName -ne $case.name -or $metadata.CompanyName -ne $case.publisher -or
                $metadata.ProductVersion -ne $phase.version) {
                throw "NSIS product metadata does not match the manifest for $output."
            }
        }
    }
}
Write-Host "PASS: built and checked two NSIS and two MSI packages from the $Scope app publish at $fixture."
if (!$WithSandbox) { return }

$wsb = (Get-Command wsb.exe -CommandType Application).Source
ConvertTo-Json -InputObject @($formats) -Depth 7 |
    Set-Content -LiteralPath "$inputDirectory/cases.json" -Encoding utf8BOM
Copy-Item -LiteralPath "$PSScriptRoot/windows-installer-guest.ps1" -Destination $inputDirectory
$inputXml = [Security.SecurityElement]::Escape($inputDirectory)
$resultXml = [Security.SecurityElement]::Escape($resultDirectory)
$config = @"
<Configuration>
  <Networking>Disable</Networking>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <MappedFolders>
    <MappedFolder><HostFolder>$inputXml</HostFolder><SandboxFolder>C:\SharpiteInstallerInput</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$resultXml</HostFolder><SandboxFolder>C:\SharpiteInstallerResults</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File C:\SharpiteInstallerInput\windows-installer-guest.ps1</Command></LogonCommand>
</Configuration>
"@
$id = [Guid]::NewGuid().ToString()
$started = $false
try {
    & $wsb start --id $id --config $config --raw
    $started = $true
    $deadline = [DateTime]::UtcNow.AddMinutes(6)
    $result = Join-Path $resultDirectory 'result.txt'
    while (!(Test-Path -LiteralPath $result -PathType Leaf) -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Seconds 2
    }
    if (!(Test-Path -LiteralPath $result -PathType Leaf)) { throw "The Sandbox installer probe did not finish. Check $resultDirectory." }
    $report = Get-Content -LiteralPath $result -Raw
    Write-Host $report
    if ($report -notmatch '^PASS:') { throw "Windows Sandbox installer probe failed. Check $resultDirectory." }
} finally {
    if ($started) { & $wsb stop --id $id --raw }
}
