#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppHost,
    [ValidateSet('x86','x64','arm64')] [Parameter(Mandatory)] [string] $Architecture,
    [string] $NativeHelper,
    [ValidateSet('wix7')] [string] $AcceptWixEula
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'MSI database inspection requires Windows.' }
if (!(Get-Command wix -CommandType Application -ErrorAction SilentlyContinue)) { throw 'Put WiX on PATH.' }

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
    -p:UseSharedCompilation=false -v:q "-p:_SpMsiWebView2$Architecture=$helper"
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
        foreach ($mode in 'skip', 'embeddedBootstrapper', 'offlineInstaller') {
            $name = "$scope-$mode"
            $webView = @{ mode = $mode; minimumVersion = $floor }
            if ($mode -ne 'skip') { $webView.installer = 'Prerequisite.exe'; $webView.sha256 = $digest }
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
                if ($properties['SharpiteWebView2Minimum'].Value -cne $floor -or
                    $properties['SharpiteWebView2Scope'].Value -cne $token -or
                    $properties['SecureCustomProperties'].Value -match '(?:^|;)SharpiteWebView2' -or
                    'WebView2MinimumHelper' -cnotin $binaries.Name) { throw "Unexpected prerequisite metadata for $name." }
                Assert-Action $actions 'CheckWebView2Minimum' 1 'WebView2MinimumHelper' 'CheckWebView2Minimum'
                Assert-Between $sequence 'CheckWebView2Minimum' 'FindRelatedProducts' 'LaunchConditions' $fresh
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
