#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppHost,
    [ValidateSet('x86','x64','arm64')] [Parameter(Mandatory)] [string] $Architecture,
    [string] $NativeHelper,
    [string] $NativeLauncher,
    [switch] $GeneratorOnly,
    [ValidateSet('wix7')] [string] $AcceptWixEula
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'MSI database inspection requires Windows.' }
if (!(Get-Command wix -CommandType Application -ErrorAction SilentlyContinue)) { throw 'Put WiX on PATH.' }
if ($GeneratorOnly -and !$NativeLauncher) { throw 'Specify a substitute PE with -NativeLauncher for generator-only checks.' }

function Assert-Pe([string] $Path, [bool] $Library) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $image = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $machine = @{ x86 = 'I386'; x64 = 'Amd64'; arm64 = 'Arm64' }[$Architecture]
            $headers = $image.PEHeaders
            if ($headers.PEHeader -eq $null -or $headers.CoffHeader.Machine -ne $machine -or
                $headers.CoffHeader.Characteristics.HasFlag([Reflection.PortableExecutable.Characteristics]::Dll) -ne $Library) {
                throw "Unexpected PE architecture or image kind at $Path."
            }
        } finally { $image.Dispose() }
    } finally { $stream.Dispose() }
}

$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = (Resolve-Path -LiteralPath $AppHost).Path
Assert-Pe $source $false
if (!$NativeHelper) { $NativeHelper = "$root/artifacts/native/win-$Architecture/sharpite_msi_webview2.dll" }
$helper = (Resolve-Path -LiteralPath $NativeHelper).Path
Assert-Pe $helper $true
$resourceOptions = @("-p:_SpMsiWebView2$Architecture=$helper")
$modes = @('skip', 'embeddedBootstrapper', 'offlineInstaller')
if ($NativeLauncher) {
    $launcher = (Resolve-Path -LiteralPath $NativeLauncher).Path
    Assert-Pe $launcher $false
    $launcherHash = (Get-FileHash -LiteralPath $launcher -Algorithm SHA256).Hash
    $resourceOptions += "-p:_SpMsiEvergreen$Architecture=$launcher"
    $modes += @('downloadBootstrapper', 'downloadBootstrapper-default')
}
$scratch = if ($env:CODEX_BUILD_OUT) { $env:CODEX_BUILD_OUT } else { Join-Path $root 'artifacts' }
$fixture = Join-Path $scratch "msi-prerequisite-$Architecture-$([Guid]::NewGuid().ToString('N'))"
$payload = Join-Path $fixture 'payload'
New-Item -ItemType Directory -Path $payload | Out-Null
Copy-Item -LiteralPath $source -Destination "$payload/App.exe"
# The separate copy is an inert packaging fixture. Nothing in either binary is executed.
Copy-Item -LiteralPath $source -Destination "$fixture/Prerequisite.exe"
$digest = (Get-FileHash -LiteralPath "$fixture/Prerequisite.exe" -Algorithm SHA256).Hash
$build = Join-Path $fixture 'build'
dotnet build "$root/src/Sharpite.Cli/Sharpite.Cli.csproj" -c Release --artifacts-path $build -m:1 `
    -p:UseSharedCompilation=false -v:q @resourceOptions
$cli = Join-Path $build 'bin/Sharpite.Cli/release/Sharpite.Cli.dll'
$bundleOptions = @(if ($AcceptWixEula) { '--accept-wix-eula'; $AcceptWixEula })
$installer = New-Object -ComObject WindowsInstaller.Installer

function Read-MsiRows($Database, [string] $Query, [string[]] $Fields) {
    $view = $Database.OpenView($Query)
    try {
        [void]$view.Execute()
        while ($record = $view.Fetch()) {
            try {
                $row = @{}
                for ($i = 0; $i -lt $Fields.Count; $i++) {
                    $row[$Fields[$i]] = $record.StringData($i + 1)
                }
                $row
            } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
        }
    } finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    }
}

function Index-Rows($Rows, [string] $Key) {
    $byKey = @{}
    foreach ($row in $Rows) { $byKey.Add($row[$Key], $row) }
    $byKey
}

function Assert-Action($Actions, [string] $Name, [int] $Type, [string] $Source, [string] $Target) {
    $row = $Actions[$Name]
    if (!$row -or [int]$row.Type -ne $Type -or $row.Source -cne $Source -or $row.Target -cne $Target) {
        throw "Unexpected MSI custom action $Name."
    }
}

function Assert-Between($Sequence, [string] $Name, [string] $Before, [string] $After, [string] $Condition) {
    $row = $Sequence[$Name]
    if (!$row -or !$Sequence[$Before] -or !$Sequence[$After] -or
        [int]$Sequence[$Before].Sequence -ge [int]$row.Sequence -or
        [int]$row.Sequence -ge [int]$Sequence[$After].Sequence -or $row.Condition -cne $Condition) {
        throw "Unexpected ordering or condition for MSI action $Name."
    }
}

$floor = '162.0.4821.3'
$fresh = 'NOT Installed AND NOT (REMOVE~="ALL")'
$needs = "$fresh AND NOT (SharpiteWebView2Ready = `"1`")"
try {
    foreach ($scope in 'currentUser', 'perMachine') {
        $user = $scope -eq 'currentUser'
        $token = if ($user) { 'user' } else { 'machine' }
        $deferredFlags = if ($user) { 0x400 } else { 0xC00 }
        foreach ($case in $modes) {
            $name = "$scope-$case"
            $online = $case.StartsWith('downloadBootstrapper', [StringComparison]::Ordinal)
            $mode = if ($online) { 'downloadBootstrapper' } else { $case }
            $webView = @{ mode = $mode }
            if ($case -ne 'downloadBootstrapper-default') {
                $webView.minimumVersion = if ($online) { '0162.00.4821.3' } else { $floor }
            }
            if ($mode -in 'embeddedBootstrapper','offlineInstaller') { $webView.installer = 'Prerequisite.exe'; $webView.sha256 = $digest }
            $manifest = @{
                id = "org.sharpite.msi.prerequisite.$([Guid]::NewGuid().ToString('N'))"
                name = 'Sharpite MSI prerequisite table probe'
                publisher = 'Sharpite test'
                executable = 'App.exe'
                version = '1.0.0'
                upgradeCode = [Guid]::NewGuid().ToString()
                scope = $scope
                webView2 = $webView
            }
            $config = Join-Path $fixture "$name.json"
            $package = Join-Path $fixture "$name.msi"
            $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config -Encoding utf8
            dotnet $cli bundle msi --input $payload --manifest $config --output $package @bundleOptions
            $database = $installer.OpenDatabase($package, 0) # MSIDBOPEN_READONLY
            try {
                $properties = Index-Rows (Read-MsiRows $database 'SELECT `Property`, `Value` FROM `Property`' @('Property','Value')) 'Property'
                $actions = Index-Rows (Read-MsiRows $database 'SELECT `Action`, `Type`, `Source`, `Target` FROM `CustomAction`' @('Action','Type','Source','Target')) 'Action'
                $sequence = Index-Rows (Read-MsiRows $database 'SELECT `Action`, `Condition`, `Sequence` FROM `InstallExecuteSequence`' @('Action','Condition','Sequence')) 'Action'
                $binaries = @(Read-MsiRows $database 'SELECT `Name` FROM `Binary`' @('Name'))
                if (($user -and $properties.ContainsKey('ALLUSERS')) -or
                    (!$user -and $properties['ALLUSERS'].Value -cne '1')) { throw "Unexpected package scope for $name." }
                if ($online) {
                    $effectiveFloor = if ($case -eq 'downloadBootstrapper-default') { '0.0.0.1' } else { $floor }
                    Assert-Action $actions 'InstallWebView2Evergreen' ($deferredFlags -bor 2) 'WebView2EvergreenLauncher' "$token $effectiveFloor"
                    Assert-Between $sequence 'InstallWebView2Evergreen' 'RemoveExistingProducts' 'InstallFiles' $fresh
                    if ('WebView2EvergreenLauncher' -cnotin $binaries.Name -or
                        'WebView2MinimumHelper' -cin $binaries.Name -or 'WebView2RuntimeInstaller' -cin $binaries.Name -or
                        $actions.ContainsKey('CheckWebView2Minimum') -or $actions.ContainsKey('VerifyWebView2Minimum') -or
                        $actions.ContainsKey('SetVerifyWebView2MinimumData') -or $actions.ContainsKey('RequireWebView2Minimum') -or
                        $properties.ContainsKey('SharpiteWebView2Minimum') -or $properties.ContainsKey('SharpiteWebView2Scope')) {
                        throw 'Online mode must leave scope and runtime checks to its deferred launcher.'
                    }
                    $export = Join-Path $fixture "$name-binaries"
                    wix msi decompile -o "$export.wxs" -x $export $package
                    $embedded = @(Get-ChildItem -LiteralPath $export -Recurse -File -Filter 'WebView2EvergreenLauncher*')
                    if ($embedded.Count -ne 1 -or (Get-FileHash -LiteralPath $embedded[0].FullName -Algorithm SHA256).Hash -cne $launcherHash) {
                        throw 'Online MSI did not contain the exact staged launcher bytes.'
                    }
                    $kind = if ($GeneratorOnly) { 'generator-only PE fixture' } else { 'native launcher' }
                    Write-Output "PASS: $Architecture $scope $case MSI exact launcher bytes, fixed arguments, deferred flags and fresh-install sequence ($kind)"
                    continue
                }
                if ($properties['SharpiteWebView2Minimum'].Value -cne $floor -or
                    $properties['SharpiteWebView2Scope'].Value -cne $token -or
                    $properties['SecureCustomProperties'].Value -match '(?:^|;)SharpiteWebView2' -or
                    'WebView2MinimumHelper' -cnotin $binaries.Name) { throw "Unexpected prerequisite metadata for $name." }
                Assert-Action $actions 'CheckWebView2Minimum' 1 'WebView2MinimumHelper' 'CheckWebView2Minimum'
                Assert-Between $sequence 'CheckWebView2Minimum' 'FindRelatedProducts' 'LaunchConditions' $fresh
                if ('WebView2EvergreenLauncher' -cin $binaries.Name) { throw "Unexpected online launcher in $mode mode." }
                if ($mode -eq 'skip') {
                    Assert-Action $actions 'RequireWebView2Minimum' 19 '' "Install or update the Microsoft Edge WebView2 Evergreen Runtime to $floor or later, then retry."
                    Assert-Between $sequence 'RequireWebView2Minimum' 'LaunchConditions' 'InstallInitialize' $needs
                    if ($actions.ContainsKey('InstallWebView2Evergreen') -or $actions.ContainsKey('VerifyWebView2Minimum') -or
                        'WebView2RuntimeInstaller' -cin $binaries.Name) { throw 'Minimum-only mode contains provisioning.' }
                } else {
                    if ('WebView2RuntimeInstaller' -cnotin $binaries.Name) { throw "Missing embedded prerequisite for $name." }
                    Assert-Action $actions 'InstallWebView2Evergreen' ($deferredFlags -bor 2) 'WebView2RuntimeInstaller' '/silent /install'
                    Assert-Action $actions 'SetVerifyWebView2MinimumData' 51 'VerifyWebView2Minimum' "$token|$floor"
                    Assert-Action $actions 'VerifyWebView2Minimum' ($deferredFlags -bor 1) 'WebView2MinimumHelper' 'VerifyWebView2Minimum'
                    Assert-Between $sequence 'InstallWebView2Evergreen' 'RemoveExistingProducts' 'SetVerifyWebView2MinimumData' $needs
                    Assert-Between $sequence 'SetVerifyWebView2MinimumData' 'InstallWebView2Evergreen' 'VerifyWebView2Minimum' $needs
                    Assert-Between $sequence 'VerifyWebView2Minimum' 'SetVerifyWebView2MinimumData' 'InstallFiles' $needs
                }
            } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
            Write-Output "PASS: $Architecture $scope $mode MSI minimum, scope, action flags and sequence"
        }
    }
} finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer) }

if ($NativeLauncher) {
    $manifest.webView2 = @{ mode = 'downloadBootstrapper'; installer = 'Prerequisite.exe'; sha256 = $digest }
    $config = Join-Path $fixture 'download-with-supplied-installer.json'
    $package = Join-Path $fixture 'download-with-supplied-installer.msi'
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $config -Encoding utf8
    $PSNativeCommandUseErrorActionPreference = $false
    try {
        $errors = dotnet $cli bundle msi --input $payload --manifest $config --output $package @bundleOptions 2>&1 | Out-String
        if ($LASTEXITCODE -eq 0 -or $errors -notmatch 'Omit installer and sha256 in webView2 downloadBootstrapper mode' -or
            (Test-Path -LiteralPath $package)) {
            throw 'Online MSI accepted a manifest-supplied prerequisite executable or digest.'
        }
    } finally { $PSNativeCommandUseErrorActionPreference = $true }
    Write-Output "PASS: $Architecture online MSI rejected installer and sha256 manifest fields"
    # GitHub Actions uses the last native exit code as the PowerShell step result.
    # The CLI rejection above has already been checked.
    $global:LASTEXITCODE = 0
}
