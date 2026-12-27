#Requires -Version 7.3
param(
    [Parameter(Mandatory)][string] $Project,
    [Parameter(Mandatory)][string] $Version,
    [string] $CrossRuntime,
    [switch] $CrossPublishOnly
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = (Resolve-Path -LiteralPath $Project).Path
$parent = Split-Path $source -Parent
$scratch = Join-Path $parent ('BuildHookProbe-' + [Guid]::NewGuid().ToString('N'))
$env:NUGET_PACKAGES = "${scratch}-cache"
New-Item -ItemType Directory -Path $scratch -Force | Out-Null
$definition = Get-ChildItem -LiteralPath $source -Filter '*.csproj' -File | Select-Object -First 1
if (!$definition) { throw 'Starter project not found.' }
foreach ($item in Get-ChildItem -LiteralPath $source -Force | Where-Object { $_.Name -notin 'bin', 'obj' }) {
    Copy-Item -LiteralPath $item.FullName -Destination $scratch -Recurse -Force
}
$consumer = Join-Path $scratch $definition.Name
[xml] $projectXml = Get-Content -LiteralPath $consumer -Raw
if (@($projectXml.Project.ItemGroup.PackageReference | Where-Object { $_.Include -eq 'Sharpite' -and $_.Version -eq $Version }).Count -ne 1) {
    throw "Starter project does not reference Sharpite $Version."
}
Set-Content "$scratch/Directory.Build.targets" @'
<Project>
  <PropertyGroup>
    <HookFlag Condition="'$(HookFlag)' == ''">$(SHARPITE_HOOK_FLAG)</HookFlag>
    <HookTrace Condition="'$(SHARPITE_HOOK_TRACE)' != ''">$(SHARPITE_HOOK_TRACE)</HookTrace>
    <HookTrace Condition="'$(HookTrace)' == ''">trace.txt</HookTrace>
  </PropertyGroup>
  <Target Name="PrepareLocalFrontend" BeforeTargets="SharpiteBindings"
          Condition="'$(DesignTimeBuild)' != 'true' and '$(SharpiteBindingsOnly)' != 'true' and ('$(SHARPITE_HOOK_PROFILE)' == 'dev' or '$(SHARPITE_HOOK_PROFILE)' == 'build')">
    <MakeDir Directories="$(BaseIntermediateOutputPath)hooks" />
    <WriteLinesToFile File="$(BaseIntermediateOutputPath)hooks/$(HookTrace)"
      Lines="profile=$(SHARPITE_HOOK_PROFILE)|config=$(Configuration)|rid=$(RuntimeIdentifier)|watch=$(SharpiteDevBuild)|flag=$(HookFlag)" />
    <Exec Condition="'$(SHARPITE_HOOK_FAIL)' != '1'" Command="dotnet --version" />
    <Exec Condition="'$(SHARPITE_HOOK_FAIL)' == '1'" Command="dotnet --sharpite-intentional-failure" />
  </Target>
</Project>
'@
Set-Content "$scratch/backend/Program.cs" @'
using Sharpite;
using var app = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.hooks." + Guid.NewGuid().ToString("N"), "Hook probe").Build();
app.WindowReady += window =>
{
    if (window.Name != "main") return;
    var marker = Path.Combine("obj", "hooks", "watched");
    if (!File.Exists(marker))
    {
        File.WriteAllText(marker, "started");
        File.WriteAllText(Path.Combine("backend", "HookWatchChange.cs"), "// Trigger an ordinary watched C# rebuild.\n");
    }
    else
    {
        Console.WriteLine("PASS: installed dev hook and watched restart");
        app.Quit();
    }
};
app.Run();
'@
Set-Content "$scratch/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Build hook probe</title>'
$trace = "$scratch/obj/hooks/trace.txt"
$env:SHARPITE_HOOK_TRACE = $null
$runtime = if ($IsWindows) { 'win-x64' } elseif ($IsMacOS) { 'osx-x64' } else { 'linux-x64' }
if ([Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -eq [Runtime.InteropServices.Architecture]::Arm64) {
    $runtime = $runtime.Replace('x64', 'arm64')
}
if ($CrossPublishOnly -and !$CrossRuntime) { throw '-CrossPublishOnly requires -CrossRuntime.' }
if ($CrossRuntime) {
    $env:SHARPITE_HOOK_PROFILE = 'build'
    $env:SHARPITE_HOOK_FLAG = 'inherited'
    $env:SHARPITE_HOOK_TRACE = 'cross-trace.txt'
    $crossOutput = "$scratch/cross-publish"
    dotnet publish $consumer -c Release -r $CrossRuntime --self-contained false -o $crossOutput `
        --configfile "$parent/NuGet.Config" -p:PublishSingleFile=false -p:HookFlag=cross-only -p:UseSharedCompilation=false
    $crossLines = @(Get-Content -LiteralPath "$scratch/obj/hooks/cross-trace.txt")
    if (!($crossLines -ccontains "profile=build|config=Release|rid=$CrossRuntime|watch=|flag=cross-only")) {
        throw "Cross-publish hook did not receive target properties: $($crossLines -join '; ')"
    }
    if (!(Test-Path -LiteralPath "$crossOutput/$([IO.Path]::GetFileNameWithoutExtension($consumer)).dll")) {
        throw 'Cross-publish did not produce the managed application.'
    }
    if ($CrossRuntime -eq 'win-x64') {
        $hostPath = Join-Path $crossOutput "$([IO.Path]::GetFileNameWithoutExtension($consumer)).exe"
        $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($hostPath))
        try {
            $reader.BaseStream.Position = 0x3c
            $peOffset = $reader.ReadInt32()
            if ($peOffset -lt 0 -or $peOffset -gt $reader.BaseStream.Length - 6) { throw 'Invalid cross-published apphost.' }
            $reader.BaseStream.Position = $peOffset
            if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
                throw 'Cross-publish did not produce a Windows x64 apphost.'
            }
        } finally { $reader.Dispose() }
    }
    $env:SHARPITE_HOOK_FAIL = '1'
    try {
        $PSNativeCommandUseErrorActionPreference = $false
        $failed = @(dotnet publish $consumer -c Release -r $CrossRuntime --self-contained false --no-restore -p:PublishSingleFile=false -p:UseSharedCompilation=false 2>&1)
        $status = $LASTEXITCODE
        if ($status -eq 0 -or !($failed -match 'MSB3073')) { throw 'The failing cross-publish hook did not stop publish.' }
    } finally {
        $PSNativeCommandUseErrorActionPreference = $true
        $env:SHARPITE_HOOK_FAIL = $null
    }
    Write-Host "PASS: installed build hook cross-publish and failure propagation ($runtime -> $CrossRuntime)"
    $env:SHARPITE_HOOK_TRACE = $null
    if ($CrossPublishOnly) { return }
}
$env:SHARPITE_HOOK_PROFILE = 'dev'
$env:SHARPITE_HOOK_FLAG = 'inherited'
dotnet build $consumer -c Debug -r $runtime --configfile "$parent/NuGet.Config" -p:HookFlag=initial-only -p:UseSharedCompilation=false
$first = @(Get-Content -LiteralPath $trace)
if ($first.Count -ne 1 -or $first[0] -cnotmatch "^profile=dev\|config=Debug\|rid=$runtime\|watch=\|flag=initial-only$") {
    throw "Initial hook did not receive expected properties: $first"
}
$env:SHARPITE_HOOK_PROFILE = 'build'
dotnet build $consumer -c Release -r $runtime --no-restore -p:HookFlag=release-only -p:UseSharedCompilation=false
$lines = @(Get-Content -LiteralPath $trace)
if (!($lines -cmatch "^profile=build\|config=Release\|rid=$runtime\|watch=\|flag=release-only$")) {
    throw "Release hook did not receive expected properties: $($lines -join '; ')"
}
$env:SHARPITE_HOOK_PROFILE = 'dev'
$env:SHARPITE_HOOK_FAIL = '1'
try {
    $PSNativeCommandUseErrorActionPreference = $false
    $failed = @(dotnet build $consumer -c Debug -r $runtime --no-restore -p:UseSharedCompilation=false 2>&1)
    $status = $LASTEXITCODE
    if ($status -eq 0 -or !($failed -match 'MSB3073')) { throw 'The failing hook command did not stop the build.' }
} finally {
    $PSNativeCommandUseErrorActionPreference = $true
    $env:SHARPITE_HOOK_FAIL = $null
}
. "$root/eng/smoke.ps1"
Invoke-SharpiteSmoke dotnet @('run', '--project', $consumer, '-c', 'Debug', '-r', $runtime, '--no-restore', '-p:HookFlag=initial-only')
$lines = @(Get-Content -LiteralPath $trace)
if (!($lines -cmatch "^profile=dev\|config=Debug\|rid=$runtime\|watch=true\|flag=inherited$")) {
    throw "The watched rebuild did not preserve the inherited profile and RID: $($lines -join '; ')"
}
Write-Host "PASS: installed build hooks, failure propagation and watched property behavior ($scratch)"
