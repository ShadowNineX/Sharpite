#Requires -Version 7.3
[CmdletBinding()]
param(
    [switch] $WithCiGuest,
    [switch] $PipeOnly,
    [ValidateSet('x86','x64','arm64')] [Parameter(Mandatory)] [string] $Architecture
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$WithCiGuest -or !$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or
    $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch' -or !$env:RUNNER_TEMP -or
    ![IO.Path]::IsPathFullyQualified($env:RUNNER_TEMP)) {
    throw 'Machine MSI staging qualification requires an explicitly selected disposable GitHub-hosted Windows runner.'
}

$expectedHost = if ($Architecture -eq 'x86') { 'x64' } else { $Architecture }
if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -ine $expectedHost) {
    throw "The $Architecture stage qualification requires a $expectedHost Windows guest."
}
if (!$PipeOnly) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        if ($identity.IsSystem -or ![Security.Principal.WindowsPrincipal]::new($identity).IsInRole(
            [Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Use an already elevated Windows runner identity.'
        }
    } finally { $identity.Dispose() }
}

$root = (Resolve-Path -LiteralPath "$PSScriptRoot/..").ProviderPath
$temporaryRoot = Get-Item -LiteralPath $env:RUNNER_TEMP
if (!$temporaryRoot.PSIsContainer -or $temporaryRoot.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
    throw 'The hosted runner temporary path must be a real directory.'
}
$fixture = Join-Path $temporaryRoot.FullName "sharpite-machine-msi-stage-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $fixture | Out-Null
$saved = @{}
foreach ($key in 'TEMP', 'TMP', 'SHARPITE_MACHINE_STAGE_TEST_ARCH', 'SHARPITE_MACHINE_STAGE_TEST_TEMP') {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
}
try {
    $env:TEMP = $fixture
    $env:TMP = $fixture
    $env:SHARPITE_MACHINE_STAGE_TEST_ARCH = $Architecture
    $env:SHARPITE_MACHINE_STAGE_TEST_TEMP = $fixture
    $output = Join-Path $fixture 'publish'
    $project = Join-Path $root 'tests/Sharpite.Tests/Sharpite.Tests.csproj'
    dotnet publish $project -c Release -r "win-$Architecture" --self-contained true -o $output `
        --artifacts-path (Join-Path $fixture 'build') -m:1 -p:UseSharedCompilation=false -v:minimal
    if ($PipeOnly) {
        & (Join-Path $output 'Sharpite.Tests.exe') -class 'Sharpite.Tests.WindowsMachineBrokerPipeTests' -explicit only -failSkips
        Write-Output "PASS: $Architecture local broker pipe reports both kernel peers and rejects incorrect peers without exchanging bytes"
        & (Join-Path $output 'Sharpite.Tests.exe') -class 'Sharpite.Tests.WindowsMachineBrokerPipeProcessHostedTests' -explicit only -failSkips
        Write-Output "PASS: $Architecture broker pipe matched both retained same-integrity processes without exchanging bytes"
    } else {
        & (Join-Path $output 'Sharpite.Tests.exe') -class 'Sharpite.Tests.WindowsMachineMsiStageHostedTests' -explicit only -failSkips
        Write-Output "PASS: $Architecture elevated protected machine MSI staging and exact cleanup on hosted Windows"
    }
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
}
