#Requires -Version 7.3
param([Parameter(Mandatory)][string] $Project, [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $Templates, [switch] $WindowsX86)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($WindowsX86 -and !$IsWindows) { throw '-WindowsX86 requires Windows.' }
$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = (Resolve-Path -LiteralPath $Project).Path
$scratch = Join-Path (Split-Path $source -Parent) ('PluginTemplate-' + [Guid]::NewGuid().ToString('N'))
$feed = "$scratch/feed"
New-Item -ItemType Directory -Path $feed -Force | Out-Null
$env:NUGET_PACKAGES = "$scratch-cache"
$env:DOTNET_CLI_HOME = "$scratch/home"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
Set-Content "$scratch/Directory.Build.props" '<Project />'
Copy-Item "$(Split-Path $source -Parent)/NuGet.Config" "$scratch/NuGet.Config"
[xml] $config = Get-Content "$scratch/NuGet.Config" -Raw
$entry = $config.CreateElement('add')
$entry.SetAttribute('key', 'plugin-template-test')
$entry.SetAttribute('value', $feed)
[void] $config.configuration.packageSources.AppendChild($entry)
$mapping = $config.CreateElement('packageSource')
$mapping.SetAttribute('key', 'plugin-template-test')
$pattern = $config.CreateElement('package')
$pattern.SetAttribute('pattern', 'ProbePlugin')
[void] $mapping.AppendChild($pattern)
[void] $config.configuration.packageSourceMapping.AppendChild($mapping)
$config.Save("$scratch/NuGet.Config")

# Test the assembled archive in a clean template hive on the consumer's platform.
dotnet new install $Templates
$plugin = "$scratch/plugin"
dotnet new sharpite-plugin -n ProbePlugin -o $plugin --no-update-check
$keyword = "$scratch/keyword"
dotnet new sharpite-plugin -n class -o $keyword --no-update-check
dotnet build "$keyword/class.csproj" --configfile "$scratch/NuGet.Config" -p:UseSharedCompilation=false
$pluginProject = "$plugin/ProbePlugin.csproj"
[xml] $pluginXml = Get-Content -LiteralPath $pluginProject -Raw
$reference = @($pluginXml.Project.ItemGroup.PackageReference | Where-Object Include -eq 'Sharpite')
if ($reference.Count -ne 1 -or $reference[0].Version -cne $Version) { throw 'Plugin template has the wrong Sharpite version.' }
dotnet pack $pluginProject -c Release -o $feed --configfile "$scratch/NuGet.Config" -p:PackageVersion=1.0.0 -p:UseSharedCompilation=false

. "$root/eng/smoke.ps1"
foreach ($expose in @($false, $true)) {
    $app = "$scratch/$(if ($expose) { 'exposed' } else { 'private' })"
    New-Item -ItemType Directory -Path "$app/backend", "$app/frontend" -Force | Out-Null
    $definition = Get-ChildItem -LiteralPath $source -Filter '*.csproj' -File | Select-Object -First 1
    if (!$definition) { throw 'Starter project not found.' }
    [xml] $projectXml = Get-Content -LiteralPath $definition.FullName -Raw
    $group = $projectXml.CreateElement('ItemGroup')
    $reference = $projectXml.CreateElement('PackageReference')
    $reference.SetAttribute('Include', 'ProbePlugin')
    $reference.SetAttribute('Version', '1.0.0')
    [void] $group.AppendChild($reference)
    [void] $projectXml.Project.AppendChild($group)
    $projectXml.Save("$app/Consumer.csproj")
    $exposure = if ($expose) { '.Expose<IPluginGreeting>()' } else { '' }
    Set-Content "$app/backend/Program.cs" @"
using ProbePlugin;
using Sharpite;
using System.Runtime.InteropServices;
if (Environment.GetEnvironmentVariable("SHARPITE_EXPECT_X86") == "1" &&
    RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException("The plugin template consumer must run in an x86 process.");

var policy = BindingCapabilities.FromJson("""
    {"version":1,"capabilities":[{"id":"local","windows":["main"],"origins":["https://sharpite.localhost","sharpite://localhost"],
      "platforms":["windows","linux","macos"],"permissions":["example.plugin.read","finish"]}]}
    """, Plugin.Permissions, """
    {"version":1,"permissions":[{"id":"finish","effect":"allow","operation":"invoke","commands":["finish.complete"]}]}
    """);
using var app = SharpiteApp.CreateBuilder(args).UsePlugin(new Plugin())
    $exposure
    .MainWindow(window => window.UseBindingPolicy(policy.Allows))
    .Expose<Finish, Finish>().Build();
app.Run();
public sealed class Finish(SharpiteApp app)
{
    public void Complete(bool passed)
    {
        Environment.ExitCode = passed ? 0 : 1;
        Console.WriteLine(passed ? "PASS: plugin template consumer" : "FAIL: plugin template consumer");
        app.Quit();
    }
}
"@
    Set-Content "$app/frontend/index.html" '<!doctype html><meta charset="utf-8"><script type="module" src="./verify.js"></script>'
    if ($expose) {
        Set-Content "$app/frontend/verify.js" @'
import { pluginGreeting, finish } from './sharpite/bindings.js';
await finish.complete(await pluginGreeting.getMessage() === 'Hello from the plugin');
'@
    } else {
        Set-Content "$app/frontend/verify.js" @'
import * as bindings from './sharpite/bindings.js';
await bindings.finish.complete(!('pluginGreeting' in bindings));
'@
    }
    if ($WindowsX86) {
        dotnet publish "$app/Consumer.csproj" -r win-x86 -c Release --self-contained true -o "$app/published" --configfile "$scratch/NuGet.Config" -p:UseSharedCompilation=false
    } else {
        dotnet build "$app/Consumer.csproj" --configfile "$scratch/NuGet.Config" -p:UseSharedCompilation=false
    }
    $declarations = Get-Content "$app/obj/Sharpite/types/bindings.d.ts" -Raw
    if ($declarations.Contains('pluginGreeting') -ne $expose) { throw 'Unexpected plugin contract exposure.' }
    if ($WindowsX86) {
        Invoke-SharpiteSmoke "$app/published/Consumer.exe" @() -Environment @{ SHARPITE_EXPECT_X86 = '1' }
    } else {
        Invoke-SharpiteSmoke dotnet @('run', '--project', "$app/Consumer.csproj", '--no-build')
    }
}
Write-Host "PASS: packaged plugin template and installed consumers ($scratch)"
