#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Cli,
    [Parameter(Mandatory)] [string] $AppHost,
    [ValidateSet('x86','x64','arm64')] [Parameter(Mandatory)] [string] $Architecture,
    [Parameter(Mandatory)] [string] $WorkDirectory,
    [switch] $BuildOnly,
    [switch] $WithCiGuest
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'MSI localization lifecycle verification requires Windows.' }
if ($BuildOnly.IsPresent -eq $WithCiGuest.IsPresent) { throw 'Choose exactly one of -BuildOnly or -WithCiGuest.' }
if ($WithCiGuest -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch')) {
    throw 'MSI localization installation requires a disposable GitHub-hosted Windows runner.'
}
if ($WithCiGuest -and [Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess) {
    throw 'Run this fixture in native 64-bit PowerShell.'
}
if (!(Get-Command wix -CommandType Application -ErrorAction SilentlyContinue)) { throw 'Put WiX on PATH.' }

$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$source = (Resolve-Path -LiteralPath $AppHost).Path
$work = (Resolve-Path -LiteralPath $WorkDirectory).Path
$Architecture = $Architecture.ToLowerInvariant()
$nonce = [Guid]::NewGuid().ToString('N')
$appId = "org.sharpite.msi.locale.$nonce"
$upgradeCode = [Guid]::NewGuid()
$marker = "SHARPITE_LOCALE_COLLISION_$nonce"
$fixture = Join-Path $work "msi-localization-lifecycle-$Architecture-$nonce"
New-Item -ItemType Directory -Path $fixture | Out-Null
$installer = New-Object -ComObject WindowsInstaller.Installer
$packages = @{}
$codes = @{}

function Read-MsiProperties([string] $Package) {
    $database = $installer.OpenDatabase($Package, 0) # MSIDBOPEN_READONLY
    try {
        $summary = $database.SummaryInformation(0)
        try { $template = $summary.Property(7) }
        finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($summary) }
        $values = @{ Template = $template }
        $view = $database.OpenView('SELECT `Property`,`Value` FROM `Property`')
        try {
            [void]$view.Execute()
            while ($record = $view.Fetch()) {
                try { $values[$record.StringData(1)] = $record.StringData(2) }
                finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
            }
        } finally {
            [void]$view.Close()
            [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
        }
        return $values
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
}

function Build-ProbePackage([string] $Phase, [string] $Version, [bool] $Localized) {
    $payload = Join-Path $fixture "payload-$Phase"
    New-Item -ItemType Directory -Path $payload | Out-Null
    Copy-Item -LiteralPath $source -Destination "$payload/App.exe"
    # This package-owned marker distinguishes the payloads without executing the apphost.
    Set-Content -LiteralPath "$payload/package-phase.txt" -Value $Phase -NoNewline
    $manifest = @{
        id = $appId
        name = "Sharpite MSI locale fixture $nonce"
        publisher = 'Sharpite fixture'
        executable = 'App.exe'
        scope = 'currentUser'
        version = $Version
        upgradeCode = $upgradeCode
    }
    if ($Localized) { $manifest.msi = @{ culture = 'fr-FR'; messages = @{ sameVersionOtherLanguage = $marker } } }
    $manifestPath = Join-Path $fixture "$Phase.json"
    $package = Join-Path $fixture "$Phase.msi"
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    dotnet $cliPath bundle msi --input $payload --manifest $manifestPath --output $package | Out-Host
    $metadata = Read-MsiProperties $package
    $platform = @{ x86 = 'Intel'; x64 = 'x64'; arm64 = 'Arm64' }[$Architecture]
    $language = if ($Localized) { '1036' } else { '1033' }
    if (!$metadata.ProductCode -or $metadata.Template -ne "$platform;$language" -or
        $metadata.ProductLanguage -cne $language -or $metadata.ProductVersion -cne $Version -or
        [Guid]$metadata.UpgradeCode -ne $upgradeCode -or $metadata.ContainsKey('ALLUSERS')) {
        throw "Unexpected read-only MSI identity for $Phase."
    }
    $packages[$Phase] = $package
    $codes[$Phase] = [Guid]::Parse($metadata.ProductCode).ToString('B').ToUpperInvariant()
}

try {
    Build-ProbePackage 'original' '1.0.0' $false
    Build-ProbePackage 'alternate' '1.0.0' $true
    Build-ProbePackage 'upgrade' '1.1.0' $true
} finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer) }
if (@($codes.Values | Select-Object -Unique).Count -ne 3) { throw 'The fixture ProductCodes must be distinct.' }
if ($BuildOnly) {
    Write-Output "PASS: prepared three current-user MSI localization packages for win-$Architecture in $fixture"
    return
}

Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class SharpiteMsiLocaleState
{
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int MsiQueryProductStateW(string productCode);
}
'@

function Assert-ProductState([string] $Phase, [int] $Expected) {
    $actual = [SharpiteMsiLocaleState]::MsiQueryProductStateW($codes[$Phase])
    if ($actual -ne $Expected) { throw "Product state for $Phase was $actual, expected $Expected." }
}

function Invoke-ProbeMsi([ValidateSet('/i','/x')] [string] $Action, [string] $Phase, [string] $LogName) {
    $log = Join-Path $fixture "$LogName.log"
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:SystemRoot 'System32/msiexec.exe'))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $fixture
    foreach ($arg in $Action, $packages[$Phase], '/qn', '/norestart', '/l*v', $log) { $start.ArgumentList.Add($arg) }
    $child = [Diagnostics.Process]::Start($start)
    try {
        if (!$child.WaitForExit(90000)) {
            $child.Kill()
            [void]$child.WaitForExit(5000)
            throw "MSI phase $LogName timed out. Log: $log"
        }
        return $child.ExitCode
    } finally { $child.Dispose() }
}

$localData = (Resolve-Path -LiteralPath ([Environment]::GetFolderPath('LocalApplicationData'))).Path
$installed = Join-Path $localData $appId
$data = Join-Path $localData "$appId.data"
$neighbor = Join-Path $localData "$appId.control.txt"
$payloadMarker = Join-Path $installed 'package-phase.txt'
$persisted = Join-Path $data 'persisted.txt'
foreach ($path in $installed, $data, $neighbor) {
    if (Test-Path -LiteralPath $path) { throw "Fixture location is already occupied: $path" }
}
foreach ($phase in 'original','alternate','upgrade') { Assert-ProductState $phase -1 }

function Assert-Payload([string] $Phase) {
    if (!(Test-Path -LiteralPath (Join-Path $installed 'App.exe') -PathType Leaf) -or
        !(Test-Path -LiteralPath $payloadMarker -PathType Leaf) -or (Get-Content -LiteralPath $payloadMarker -Raw) -cne $Phase) {
        throw "Unexpected package-owned files after $Phase."
    }
}

function Assert-DataSurvived {
    if (!(Test-Path -LiteralPath $persisted -PathType Leaf) -or (Get-Content -LiteralPath $persisted -Raw) -cne $nonce -or
        !(Test-Path -LiteralPath $neighbor -PathType Leaf) -or (Get-Content -LiteralPath $neighbor -Raw) -cne $nonce) {
        throw 'Fixture data or the unrelated sentinel changed.'
    }
}

try {
    if ((Invoke-ProbeMsi '/i' 'original' 'install-original') -ne 0) { throw 'Original MSI failed to install.' }
    Assert-ProductState 'original' 5
    Assert-Payload 'original'
    New-Item -ItemType Directory -Path $data | Out-Null
    Set-Content -LiteralPath $persisted -Value $nonce -NoNewline
    Set-Content -LiteralPath $neighbor -Value $nonce -NoNewline

    $rejection = Invoke-ProbeMsi '/i' 'alternate' 'reject-same-version'
    $rejectLog = Join-Path $fixture 'reject-same-version.log'
    if ($rejection -ne 1603 -or !(Test-Path -LiteralPath $rejectLog -PathType Leaf) -or
        !(Select-String -LiteralPath $rejectLog -SimpleMatch $marker -Quiet)) {
        throw "Same-version localization did not hit its specific launch condition (MSI exit $rejection)."
    }
    Assert-ProductState 'original' 5
    Assert-ProductState 'alternate' -1
    Assert-Payload 'original'
    Assert-DataSurvived
    Write-Host 'PASS: rejected the other locale at the same version'

    if ((Invoke-ProbeMsi '/i' 'upgrade' 'install-upgrade') -ne 0) { throw 'Cross-language MSI upgrade failed.' }
    Assert-ProductState 'original' -1
    Assert-ProductState 'alternate' -1
    Assert-ProductState 'upgrade' 5
    Assert-Payload 'upgrade'
    Assert-DataSurvived
    Write-Host 'PASS: newer localized MSI replaced the English registration and payload and preserved data'

    if ((Invoke-ProbeMsi '/x' 'upgrade' 'uninstall-upgrade') -ne 0) { throw 'Localized MSI uninstall failed.' }
    foreach ($phase in 'original','alternate','upgrade') { Assert-ProductState $phase -1 }
    if (Test-Path -LiteralPath $installed) { throw 'Localized uninstall left the package directory.' }
    Assert-DataSurvived
    Write-Output "PASS: win-$Architecture localized MSI uninstall removed only the package"
} finally {
    foreach ($phase in 'upgrade','alternate','original') {
        if ([SharpiteMsiLocaleState]::MsiQueryProductStateW($codes[$phase]) -notin 1, 5) { continue }
        try {
            $cleanup = Invoke-ProbeMsi '/x' $phase "cleanup-$phase"
            if ($cleanup -notin 0,1605,1614) { Write-Warning "MSI cleanup for $phase returned $cleanup." }
        } catch { Write-Warning "Could not remove fixture product $phase. $($_.Exception.Message)" }
    }
    foreach ($path in $persisted, $neighbor) {
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }
    if ((Test-Path -LiteralPath $data -PathType Container) -and !(Get-ChildItem -LiteralPath $data -Force)) {
        Remove-Item -LiteralPath $data
    }
}
