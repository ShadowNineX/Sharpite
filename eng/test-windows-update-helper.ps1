#Requires -Version 7.3
[CmdletBinding()]
param([ValidateSet('x86', 'x64', 'arm64')] [string] $Architecture = 'x64')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'The portable updater probe requires Windows.' }
$root = (Resolve-Path "$PSScriptRoot/..").Path
$helper = Join-Path $root "artifacts/native/win-$Architecture/sharpite_update.exe"
if (!(Test-Path -LiteralPath $helper -PathType Leaf)) { throw "Build the $Architecture updater first: $helper" }
$fixture = Join-Path $root ("artifacts/windows-update-helper-$Architecture-" + [Guid]::NewGuid().ToString('N'))
$project = Join-Path $fixture 'project'
$publish = Join-Path $fixture 'publish'
New-Item -ItemType Directory -Path $project -Force | Out-Null
Copy-Item -LiteralPath "$root/tests/Fixtures/UpdateHelperProbe/UpdateHelperProbe.csproj", "$root/tests/Fixtures/UpdateHelperProbe/Program.cs" -Destination $project
$config = Join-Path $fixture 'NuGet.Config'
Set-Content -LiteralPath $config -Encoding utf8 -Value '<configuration><packageSources><clear /></packageSources></configuration>'
$priorCertificate = $env:DOTNET_GENERATE_ASPNET_CERTIFICATE
$priorTools = $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH
$priorTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT
try {
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    & dotnet publish (Join-Path $project 'UpdateHelperProbe.csproj') -c Release -r "win-$Architecture" --self-contained true --configfile $config -o $publish -p:UseSharedCompilation=false -v:q
    if ($LASTEXITCODE -ne 0) { throw "Could not publish the $Architecture update fixture ($LASTEXITCODE)." }
} finally {
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = $priorCertificate
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $priorTools
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = $priorTelemetry
}

function Wait-ForFile([string] $Path, [string] $Stage, [int] $Seconds) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $Path -PathType Leaf)) {
        $errorFile = Join-Path $Stage 'probe-error.txt'
        if (Test-Path -LiteralPath $errorFile -PathType Leaf) { throw "Fixture app failed: $(Get-Content -LiteralPath $errorFile -Raw)" }
        if ($timer.Elapsed.TotalSeconds -ge $Seconds) { throw "Timed out waiting for $Path. Fixture: $fixture" }
        Start-Sleep -Milliseconds 50
    }
}
function Start-Fixture([string] $Image, [string] $Scenario, [string] $Stage) {
    $start = [Diagnostics.ProcessStartInfo]::new($Image)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = Split-Path -Parent $Image
    $start.ArgumentList.Add($Scenario)
    $start.ArgumentList.Add($Stage)
    $start.Environment.Remove('SHARPITE_WINDOWS_UPDATE_READY') | Out-Null
    return [Diagnostics.Process]::Start($start)
}
function Assert-Equal($Actual, $Expected, [string] $Description) {
    if ($Actual -cne $Expected) { throw "$Description. Expected '$Expected', got '$Actual'. Fixture: $fixture" }
}
function Stop-FixtureProcess([string] $Marker, [string] $ExpectedImage) {
    if (!(Test-Path -LiteralPath $Marker -PathType Leaf)) { return }
    $value = Get-Content -LiteralPath $Marker -Raw
    $processId = 0
    if (![int]::TryParse($value, [ref]$processId) -or $processId -le 0) { return }
    try { $process = [Diagnostics.Process]::GetProcessById($processId) }
    catch [ArgumentException] { return }
    try {
        if ($process.HasExited -or $process.WaitForExit(5000)) { return }
        if ($process.MainModule.FileName -ine $ExpectedImage) {
            Write-Warning "Fixture process ID $processId no longer identifies the expected image; leaving it alone."
            return
        }
        $process.Kill($true)
        if (!$process.WaitForExit(5000)) { Write-Warning "Fixture process $processId did not exit after termination." }
    } catch [InvalidOperationException] { }
    catch [System.ComponentModel.Win32Exception] { Write-Warning "Could not inspect fixture process $processId; leaving it alone." }
    finally { $process.Dispose() }
}

foreach ($scenario in 'mismatch', 'bad-ready', 'success') {
    $app = Join-Path $fixture $scenario
    New-Item -ItemType Directory -Path $app | Out-Null
    Get-ChildItem -LiteralPath $publish -Force | Copy-Item -Destination $app -Recurse
    $image = Join-Path $app 'UpdateHelperProbe.exe'
    $original = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash
    $stage = Join-Path $app ('.sharpite-win-update-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage | Out-Null
    Copy-Item -LiteralPath $helper -Destination (Join-Path $stage 'sharpite_update.exe')
    $package = Join-Path $stage 'package.exe'
    Copy-Item -LiteralPath $image -Destination $package
    $stream = [IO.File]::Open($package, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.WriteByte(0x37) } finally { $stream.Dispose() }
    $replacement = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
    if ($replacement -eq $original) { throw 'The test replacement did not differ from the original.' }
    try {
        $parent = Start-Fixture $image $scenario $stage
        try {
            if (!$parent.WaitForExit(30000)) {
                $parent.Kill($true)
                throw "The $scenario fixture parent did not exit. Fixture: $fixture"
            }
            if ($parent.ExitCode -ne 0) {
                $detail = Join-Path $stage 'probe-error.txt'
                if (Test-Path -LiteralPath $detail) { throw "The $scenario fixture parent failed: $(Get-Content -LiteralPath $detail -Raw)" }
                throw "The $scenario fixture parent exited with code $($parent.ExitCode)."
            }
        } finally { $parent.Dispose() }
        $resultPath = Join-Path $stage 'result.json'
        Wait-ForFile $resultPath $stage 65
        $result = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
        $expectedStage = switch ($scenario) { 'mismatch' { 'verify' } 'bad-ready' { 'rolled-back' } 'success' { 'complete' } }
        Assert-Equal $result.stage $expectedStage "$scenario result stage"
        Assert-Equal ([int]$result.code) $(if ($scenario -eq 'success') { 0 } else { 13 }) "$scenario result code"
        $current = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash
        if ($scenario -eq 'success') {
            Assert-Equal $current $replacement 'Successful replacement bytes'
            $backup = Join-Path $stage 'previous.exe'
            if (!(Test-Path -LiteralPath $backup -PathType Leaf)) { throw 'Successful update did not retain the backup.' }
            Assert-Equal (Get-FileHash -LiteralPath $backup -Algorithm SHA256).Hash $original 'Successful update backup bytes'
            Wait-ForFile (Join-Path $stage 'replacement-exited') $stage 20
            if (Test-Path -LiteralPath (Join-Path $stage 'original-restarted')) { throw 'Successful update unexpectedly restarted the original.' }
        } else {
            Assert-Equal $current $original "$scenario preserved original bytes"
            Wait-ForFile (Join-Path $stage 'original-restarted') $stage 20
            Assert-Equal (Get-Content -LiteralPath (Join-Path $stage 'restored-identity') -Raw) (Get-Content -LiteralPath (Join-Path $stage 'original-identity') -Raw) "$scenario preserved original file identity"
            if ($scenario -eq 'mismatch' -and (Test-Path -LiteralPath (Join-Path $stage 'replacement-started'))) { throw 'Hash mismatch launched the replacement.' }
            if ($scenario -eq 'bad-ready') {
                Wait-ForFile (Join-Path $stage 'replacement-started') $stage 5
                $failedPid = [int](Get-Content -LiteralPath (Join-Path $stage 'replacement-started') -Raw)
                try {
                    $failedProcess = [Diagnostics.Process]::GetProcessById($failedPid)
                    try { if (!$failedProcess.HasExited) { throw 'The failed replacement is still running after rollback.' } }
                    finally { $failedProcess.Dispose() }
                } catch [ArgumentException] { }
                if (Test-Path -LiteralPath (Join-Path $stage 'replacement-escaped')) { throw 'The failed replacement escaped rollback termination.' }
            }
        }
        Write-Host "PASS: $Architecture portable $scenario ($($result.stage), $($result.code))."
    } finally {
        Stop-FixtureProcess (Join-Path $stage 'helper-pid') (Join-Path $stage 'sharpite_update.exe')
        Stop-FixtureProcess (Join-Path $stage 'replacement-started') $image
        Stop-FixtureProcess (Join-Path $stage 'original-restarted') $image
    }
}
Write-Host "PASS: Windows portable update helper recovery. Fixture: $fixture"
