#Requires -Version 7.3
param(
    [Parameter(Mandatory)] [string] $Cli,
    [ValidateSet('x86', 'x64', 'arm64')] [string[]] $Architecture = @('x86', 'x64', 'arm64')
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'This compiler and archive inspection fixture requires Windows.' }
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
foreach ($tool in 'makensis.exe', 'wix.exe', '7z.exe') {
    if (!(Get-Command $tool -CommandType Application -ErrorAction SilentlyContinue)) {
        throw "Put $tool on PATH before running this compile-only fixture."
    }
}

$root = (Resolve-Path -LiteralPath "$PSScriptRoot/..").Path
$output = if ($env:CODEX_BUILD_OUT) { $env:CODEX_BUILD_OUT } else { Join-Path $root 'artifacts' }
$scratch = Join-Path $output "windows-sign-command-$([Guid]::NewGuid().ToString('N'))"
$projectRoot = Join-Path $scratch 'signer fixture'
New-Item -ItemType Directory -Path $projectRoot, "$scratch/tmp" | Out-Null
$env:TEMP = "$scratch/tmp"
$env:TMP = $env:TEMP
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:UseSharedCompilation = 'false'
Set-Content -LiteralPath "$scratch/Directory.Build.props" '<Project />'
Set-Content -LiteralPath "$projectRoot/Probe.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
'@
Set-Content -LiteralPath "$projectRoot/Program.cs" @'
using System.Security.Cryptography;
using System.Text.Json;

if (args is not [var mode, var trace, "literal spaced profile", var artifact] ||
    !Path.IsPathFullyQualified(artifact) || !File.Exists(artifact) ||
    Environment.CurrentDirectory != Path.GetDirectoryName(trace))
    return 23;

bool app = Path.GetFileName(artifact) == "Probe.exe";
if (app) File.AppendAllText(artifact, "Sharpite inert signing fixture marker");
string digest;
using (var stream = File.OpenRead(artifact)) digest = Convert.ToHexString(SHA256.HashData(stream));
File.AppendAllText(trace, JsonSerializer.Serialize(new { app, artifact, digest }) + Environment.NewLine);
if (mode == "replace-final" && !app)
{
    File.Delete(artifact);
    Directory.CreateDirectory(artifact);
}
return mode == "fail-final" && !app ? 42 : 0;
'@

$project = Join-Path $projectRoot 'Probe.csproj'
$signer = Join-Path $scratch 'local signer'
& $dotnet build $project -c Release -o $signer -p:NuGetAudit=false -m:1 --disable-build-servers -v:q
$signerPath = Join-Path $signer 'Probe.dll'

function Set-Recipe([string] $Path, [string] $Mode, [string] $Trace, [string[]] $ArtifactArguments = @('%1')) {
    @{ cmd = $dotnet; args = @($signerPath, $Mode, $Trace, 'literal spaced profile') + $ArtifactArguments } |
        ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $Path
}

function Read-Receipt([string] $Trace) {
    $entries = @(Get-Content -LiteralPath $Trace | ForEach-Object { ConvertFrom-Json $_ })
    if ($entries.Count -ne 2 -or !$entries[0].app -or $entries[1].app -or $entries[0].artifact -ceq $entries[1].artifact) {
        throw 'Expected one staged app signing call followed by one installer signing call.'
    }
    $entries
}

function Assert-Failure([string] $Message, [string[]] $CliArguments) {
    $PSNativeCommandUseErrorActionPreference = $false
    $messages = @(& $dotnet $cliPath @CliArguments 2>&1)
    if (!$LASTEXITCODE -or !($messages -match $Message)) { throw "Expected controlled failure '$Message': $messages" }
}

foreach ($arch in $Architecture) {
    $work = Join-Path $scratch "$arch package"
    New-Item -ItemType Directory -Path $work | Out-Null
    $publish = Join-Path $work 'published source'
    & $dotnet publish $project -c Release -r win-$arch --self-contained false -o $publish -p:NuGetAudit=false -m:1 --disable-build-servers -v:q
    $app = Join-Path $publish 'Probe.exe'
    $original = (Get-FileHash -LiteralPath $app).Hash
    $manifestPath = Join-Path $work 'manifest.json'
    @{
        id = 'org.sharpite.probe.sign-command'; name = 'Sharpite signing command probe'; version = '1.0.0'
        publisher = 'Sharpite inert fixture'; executable = 'Probe.exe'; upgradeCode = [Guid]::NewGuid().ToString()
    } | ConvertTo-Json | Set-Content -LiteralPath $manifestPath

    foreach ($format in 'nsis', 'msi') {
        $extension = if ($format -eq 'nsis') { 'exe' } else { 'msi' }
        $destination = Join-Path $work "output $format.$extension"
        $recipe = Join-Path $work "$format recipe.json"
        $trace = Join-Path $work "$format trace.jsonl"
        Set-Recipe $recipe 'pass' $trace
        $arguments = @('bundle', $format, '--input', $publish, '--manifest', $manifestPath, '--sign-command', $recipe)
        & $dotnet $cliPath @arguments --output $destination
        $calls = @(Read-Receipt $trace)
        if ($calls[0].artifact -ieq $app -or $calls[1].artifact -ieq $destination -or
            $calls[0].digest -eq $original -or (Get-FileHash -LiteralPath $destination).Hash -cne $calls[1].digest) {
            throw 'The signer did not receive both staged files, or the finished installer changed after signing.'
        }

        $extracted = Join-Path $work "extracted $format"
        if ($format -eq 'nsis') { 7z.exe x -y -bso0 -bsp0 $destination "-o$extracted" }
        else { wix.exe msi decompile -o "$work/extracted.wxs" -x $extracted $destination }
        $embedded = @(Get-ChildItem -LiteralPath $extracted -Recurse -File | Where-Object {
            $_.Length -gt 0 -and (Get-FileHash -LiteralPath $_.FullName).Hash -ceq $calls[0].digest
        })
        if ($embedded.Count -ne 1 -or (Get-FileHash -LiteralPath $app).Hash -cne $original) {
            throw 'The installer did not embed the exact staged apphost, or the signer modified the source publish.'
        }
        Write-Output "PASS: $arch $format signing command argument and artifact handoff, compile and embedded apphost digest."

        if ($arch -ne $Architecture[0]) { continue }
        $failed = Join-Path $work "failed $format.$extension"
        $failedTrace = Join-Path $work "$format failure trace.jsonl"
        Set-Recipe $recipe 'fail-final' $failedTrace
        Assert-Failure 'Windows signing command exited with code 42' ($arguments + @('--output', $failed))
        [void] (Read-Receipt $failedTrace)
        if ((Test-Path -LiteralPath $failed) -or @(Get-ChildItem -LiteralPath $work -Filter '.sharpite-*' -Force).Count) {
            throw 'A signing failure left a published or partial installer.'
        }
        $replacementTrace = Join-Path $work "$format replacement trace.jsonl"
        Set-Recipe $recipe 'replace-final' $replacementTrace
        Assert-Failure 'nonempty regular files without links' ($arguments + @('--output', $failed))
        [void] (Read-Receipt $replacementTrace)
        if ((Test-Path -LiteralPath $failed) -or @(Get-ChildItem -LiteralPath $work -Filter '.sharpite-*' -Force).Count) {
            throw 'Replacing the staged file with a directory left a public or partial installer.'
        }
        Assert-Failure 'Package already exists' ($arguments + @('--output', $destination))
        if ((Get-FileHash -LiteralPath $destination).Hash -cne $calls[1].digest) { throw 'The existing installer changed.' }
        foreach ($invalid in 'omit', 'duplicate', 'embedded') {
            $placeholders = switch ($invalid) {
                'omit' { 'no placeholder' }
                'duplicate' { '%1'; '%1' }
                'embedded' { '--file=%1' }
            }
            Set-Recipe $recipe 'pass' "$work/invalid trace.jsonl" @($placeholders)
            Assert-Failure 'one standalone %1 artifact placeholder' ($arguments + @('--output', $failed))
        }
        if (Test-Path -LiteralPath "$work/invalid trace.jsonl") { throw 'The invalid signing command executed.' }
        $cmdJson = ConvertTo-Json -InputObject $dotnet -Compress
        $malformed = @(
            '{"args":["%1"]}', ('{"cmd":' + $cmdJson + '}'),
            '{"cmd":null,"args":["%1"]}', ('{"cmd":' + $cmdJson + ',"args":null}'),
            ('{"cmd":' + $cmdJson + ',"args":["%1"],"unsupportedOption":true}'),
            ('{"cmd":' + $cmdJson + ',"args":[],"args":["%1"]}')
        )
        foreach ($json in $malformed) {
            Set-Content -LiteralPath $recipe $json
            Assert-Failure 'cmd|args|unsupportedOption' ($arguments + @('--output', $failed))
            if (Test-Path -LiteralPath $failed) { throw 'The malformed signing command published an installer.' }
        }
        if ($format -eq 'msi') {
            Assert-Failure 'without --emit-authoring' ($arguments + @('--emit-authoring', (Join-Path $work 'authoring')))
        }
        Write-Output "PASS: $format signing failure, staged artifact replacement, existing output protection and invalid recipes."
    }
}
Write-Output "Compile-only signing command evidence: $scratch"
