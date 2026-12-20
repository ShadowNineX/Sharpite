#Requires -Version 7.3
param(
    [Parameter(Mandatory)] [string] $PublishedDirectory,
    [Parameter(Mandatory)] [string] $RuntimeInstaller,
    [ValidateSet('embeddedBootstrapper', 'offlineInstaller')] [string] $Mode = 'embeddedBootstrapper',
    [ValidateSet('currentUser', 'perMachine')] [string] $Scope = 'currentUser',
    [string] $Executable = 'Sharpite.Demo.exe',
    [string] $MinimumVersion
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Run this package inspection on Windows.' }
foreach ($tool in 'makensis.exe', 'wix.exe', '7z.exe') {
    if (!(Get-Command $tool -CommandType Application -ErrorAction SilentlyContinue)) {
        throw "Put $tool on PATH before running this probe."
    }
}

$published = (Resolve-Path -LiteralPath $PublishedDirectory).Path
$installer = (Resolve-Path -LiteralPath $RuntimeInstaller).Path
$digest = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/windows-evergreen-$id"
New-Item -ItemType Directory -Path $probe | Out-Null
$build = Join-Path $probe 'cli'
dotnet build "$root/src/Sharpite.Cli/Sharpite.Cli.csproj" -c Release -o $build -p:UseSharedCompilation=false -warnaserror -v:q
$cli = Join-Path $build 'Sharpite.Cli.dll'

$manifest = @{
    id = "org.sharpite.probe.evergreen.$id"
    name = 'Sharpite Evergreen installer probe'
    publisher = 'Sharpite Test Publisher'
    executable = $Executable
    scope = $Scope
    version = '1.0.0'
    upgradeCode = [Guid]::NewGuid().ToString()
    webView2 = @{ mode = $Mode; installer = $installer; sha256 = $digest }
}
if ($MinimumVersion) { $manifest.webView2.minimumVersion = $MinimumVersion }
$manifestPath = Join-Path $probe 'manifest.json'
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath
$nsis = Join-Path $probe 'setup.exe'
$msi = Join-Path $probe 'package.msi'
dotnet $cli bundle nsis --input $published --manifest $manifestPath --output $nsis
dotnet $cli bundle msi --input $published --manifest $manifestPath --output $msi

function Confirm-EmbeddedHash($Files, [string] $Format) {
    $files = @($Files)
    if ($files.Count -ne 1 -or (Get-FileHash -LiteralPath $files[0].FullName -Algorithm SHA256).Hash -ne $digest) {
        throw "$Format did not contain exactly one WebView2 installer with the expected SHA-256 digest."
    }
}

$nsisContents = Join-Path $probe 'nsis-extracted'
7z.exe x -y -bso0 -bsp0 $nsis "-o$nsisContents"
Confirm-EmbeddedHash (Get-ChildItem -LiteralPath $nsisContents -Recurse -File -Filter 'webview2-evergreen.exe') 'NSIS'

$msiContents = Join-Path $probe 'msi-exported'
$authoring = Join-Path $probe 'package.wxs'
wix.exe msi decompile -o $authoring -x $msiContents $msi
Confirm-EmbeddedHash (Get-ChildItem -LiteralPath $msiContents -Recurse -File -Filter 'WebView2RuntimeInstaller*') 'MSI'
[xml] $package = Get-Content -LiteralPath $authoring -Raw
$action = $package.SelectSingleNode("//*[local-name()='CustomAction' and @Id='InstallWebView2Evergreen']")
if (!$action) { throw 'The MSI prerequisite action is missing.' }
$impersonate = $action.GetAttribute('Impersonate') -ne 'no'
if ($action.GetAttribute('ExeCommand') -ne '/silent /install' -or
    $action.GetAttribute('Execute') -ne 'deferred' -or
    $action.GetAttribute('BinaryRef') -ne 'WebView2RuntimeInstaller' -or
    $action.GetAttribute('Return') -notin '', 'check' -or $impersonate -ne ($Scope -eq 'currentUser')) {
    throw 'The MSI prerequisite action does not match the selected scope and silent execution contract.'
}
$sequence = $package.SelectSingleNode("//*[local-name()='InstallExecuteSequence']")
$provision = $sequence.SelectSingleNode("*[local-name()='Custom' and @Action='InstallWebView2Evergreen']")
$initialize = $sequence.SelectSingleNode("*[local-name()='InstallInitialize']")
$installFiles = $sequence.SelectSingleNode("*[local-name()='InstallFiles']")
if ([int] $provision.Sequence -le [int] $initialize.Sequence -or
    [int] $provision.Sequence -ge [int] $installFiles.Sequence -or
    $provision.Condition -notmatch 'NOT Installed' -or $provision.Condition -notmatch 'REMOVE') {
    throw 'The MSI prerequisite must run before app files on new installs and upgrades.'
}
if ($MinimumVersion) {
    $launch = $sequence.SelectSingleNode("*[local-name()='LaunchConditions']")
    $check = $sequence.SelectSingleNode("*[local-name()='Custom' and @Action='CheckWebView2Minimum']")
    $recheck = $sequence.SelectSingleNode("*[local-name()='Custom' and @Action='VerifyWebView2Minimum']")
    $floor = $package.SelectSingleNode("//*[local-name()='Property' and @Id='SharpiteWebView2Minimum']")
    if (!$check -or !$recheck -or !$floor -or $floor.Value -ne ([version] $MinimumVersion).ToString(4) -or
        [int] $check.Sequence -ge [int] $launch.Sequence -or
        [int] $recheck.Sequence -le [int] $provision.Sequence -or [int] $recheck.Sequence -ge [int] $installFiles.Sequence -or
        $recheck.Condition -ne $provision.Condition -or $provision.Condition -notmatch 'SharpiteWebView2Ready') {
        throw 'The MSI must check the minimum version before provisioning and recheck it before installing app files.'
    }
}

$badManifest = $manifest.Clone()
$badManifest.webView2 = $manifest.webView2.Clone()
$badManifest.webView2.sha256 = '0' * 64
$badManifestPath = Join-Path $probe 'invalid-digest.json'
$badManifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $badManifestPath
$badOutput = Join-Path $probe 'invalid.exe'
$PSNativeCommandUseErrorActionPreference = $false
try {
    $errorOutput = dotnet $cli bundle nsis --input $published --manifest $badManifestPath --output $badOutput 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or $errorOutput -notmatch 'does not match webView2.sha256' -or (Test-Path -LiteralPath $badOutput)) {
        throw 'A mismatched WebView2 installer digest should prevent package creation.'
    }
} finally { $PSNativeCommandUseErrorActionPreference = $true }

Write-Output "PASS: $Scope NSIS and MSI packages contain the exact $Mode payload. The MSI action matches the install scope and a mismatched digest was rejected. See $probe."
