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
$watchFixture = "${scratch}-watch"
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
  <ItemGroup Condition="'$(SHARPITE_WATCH_FIXTURE_ROOT)' != ''">
    <SharpiteDevWatchDirectory Include="../$(SHARPITE_WATCH_FIXTURE_NAME)/Shared Inputs" />
    <SharpiteDevWatchDirectory Include="$(SHARPITE_WATCH_FIXTURE_ROOT)/Shared Inputs/Nested" />
    <SharpiteDevWatchDirectory Include="$(SHARPITE_WATCH_FIXTURE_ROOT)/Shared Inputs" />
    <SharpiteDevWatchDirectory Include="obj" />
    <EmbeddedResource Include="$(SHARPITE_WATCH_FIXTURE_ROOT)/Shared Inputs/Nested/value.json" LogicalName="watch-value.json" />
  </ItemGroup>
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
app.WindowReady += async window =>
{
    if (window.Name != "main") return;
    if (args is not ["--watch-file", "@literal", "one argument", "--", "--last"])
    {
        Console.Error.WriteLine("Received different application arguments.");
        app.Exit(2);
        return;
    }
    var steps = Path.Combine("obj", "hooks", "watched");
    var step = File.Exists(steps) ? File.ReadAllText(steps) : "initial";
    var external = Environment.GetEnvironmentVariable("SHARPITE_WATCH_FIXTURE_ROOT")!;
    using var resource = typeof(Program).Assembly.GetManifestResourceStream("watch-value.json")!;
    using var reader = new StreamReader(resource);
    var value = reader.ReadToEnd().Trim();
    if (step == "initial" && value == "1")
    {
        File.WriteAllText(steps, "project");
        File.WriteAllText(Path.Combine("backend", "HookWatchChange.cs"), "// Trigger an ordinary watched C# rebuild.\n");
    }
    else if (step == "project" && value == "1")
    {
        File.WriteAllText(steps, "external");
        File.WriteAllText(Path.Combine("obj", "hooks", "ignored.json"), "2");
        File.WriteAllText(Path.Combine(external, "Shared Inputs", "obj", "ignored.json"), "2");
        File.WriteAllText(Path.Combine(external, "Unwatched", "unrelated.json"), "2");
        await Task.Delay(TimeSpan.FromSeconds(2));
        var saved = Path.Combine(external, "Shared Inputs", "obj", "save.json");
        File.WriteAllText(saved, "2");
        File.Move(saved, Path.Combine(external, "Shared Inputs", "Nested", "value.json"), overwrite: true);
    }
    else if (step == "external" && value == "2")
    {
        Console.WriteLine("PASS: installed dev hook restarted after an external watched resource changed; application arguments preserved");
        app.Quit();
    }
    else
    {
        Console.Error.WriteLine($"Unexpected watched restart at {step} with resource value {value}.");
        app.Exit(3);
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
$shared = Join-Path $watchFixture 'Shared Inputs'
$nested = Join-Path $shared Nested
$generated = Join-Path $shared obj
$unwatched = Join-Path $watchFixture Unwatched
New-Item -ItemType Directory -Path $nested, $generated, $unwatched | Out-Null
Set-Content -LiteralPath (Join-Path $nested 'value.json') -Value '1'
if ($IsWindows) { New-Item -ItemType Junction -Path (Join-Path $shared 'Linked') -Target $unwatched | Out-Null }
else { New-Item -ItemType SymbolicLink -Path (Join-Path $shared 'Linked') -Target $unwatched | Out-Null }
$env:SHARPITE_WATCH_FIXTURE_ROOT = $watchFixture
$env:SHARPITE_WATCH_FIXTURE_NAME = Split-Path $watchFixture -Leaf
try {
    Invoke-SharpiteSmoke dotnet @('run', '--project', $consumer, '-c', 'Debug', '-r', $runtime, '--no-restore',
        '-p:HookFlag=initial-only', '--', '--watch-file', '@literal', 'one argument', '--', '--last')
} finally {
    $env:SHARPITE_WATCH_FIXTURE_ROOT = $null
    $env:SHARPITE_WATCH_FIXTURE_NAME = $null
}
$lines = @(Get-Content -LiteralPath $trace)
if (@($lines -cmatch "^profile=dev\|config=Debug\|rid=$runtime\|watch=true\|flag=inherited$").Count -ne 2) {
    throw "Expected two watched rebuilds preserving the inherited profile and RID: $($lines -join '; ')"
}
Write-Host "PASS: installed build hooks, failure propagation and watched property behavior ($scratch)"
