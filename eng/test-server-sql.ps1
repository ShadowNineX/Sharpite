#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsLinux -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Linux' -or $env:SHARPITE_CI_RUNNER -cne 'github-hosted') {
    throw 'Server SQL integration is restricted to disposable GitHub-hosted Linux runners.'
}
if (!$env:SHARPITE_POSTGRES_CONNECTION -or !$env:SHARPITE_MYSQL_CONNECTION) { throw 'Both CI connection settings are required.' }
$root = (Resolve-Path "$PSScriptRoot/..").Path
$project = "$root/tests/Fixtures/ServerSqlProbe/ServerSqlProbe.csproj"
. "$root/eng/smoke.ps1"
dotnet build $project -c Release -p:UseSharedCompilation=false -warnaserror
Invoke-SharpiteSmoke dotnet @("$root/tests/Fixtures/ServerSqlProbe/bin/Release/net11.0/ServerSqlProbe.dll") -TimeoutSeconds 90
