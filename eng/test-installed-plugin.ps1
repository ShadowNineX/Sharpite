param([Parameter(Mandatory)] [string] $Project, [Parameter(Mandatory)] [string] $Version,
    [switch] $WindowsX86)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($WindowsX86 -and !$IsWindows) { throw '-WindowsX86 requires Windows.' }
$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = (Resolve-Path $Project).Path
$scratch = "$root/artifacts/installed-plugin-$([Guid]::NewGuid().ToString('N'))"
# Run in a separate process. Keep the synthetic plugin out of the other consumer caches.
$env:NUGET_PACKAGES = "$scratch/packages"
$feed = "$scratch/feed"
$plugin = "$scratch/plugin"
New-Item -ItemType Directory -Path $feed, $plugin | Out-Null
Set-Content "$scratch/Directory.Build.props" '<Project />'
Copy-Item "$(Split-Path $source -Parent)/NuGet.Config" "$scratch/NuGet.Config"
[xml] $config = Get-Content "$scratch/NuGet.Config" -Raw
$entry = $config.CreateElement('add')
$entry.SetAttribute('key', 'installed-plugin')
$entry.SetAttribute('value', $feed)
[void] $config.configuration.packageSources.AppendChild($entry)
$mapping = $config.CreateElement('packageSource')
$mapping.SetAttribute('key', 'installed-plugin')
$pattern = $config.CreateElement('package')
$pattern.SetAttribute('pattern', 'Sharpite.SmokePlugin')
[void] $mapping.AppendChild($pattern)
[void] $config.configuration.packageSourceMapping.AppendChild($mapping)
$config.Save("$scratch/NuGet.Config")
Set-Content "$plugin/Plugin.csproj" @"
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><PackageId>Sharpite.SmokePlugin</PackageId><Version>1.0.0</Version></PropertyGroup><ItemGroup><PackageReference Include="Sharpite" Version="$Version" ExcludeAssets="build;buildTransitive" /></ItemGroup></Project>
"@
Set-Content "$plugin/Plugin.cs" @'
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sharpite;
namespace SmokePlugin;
public interface IPluginGreeting { string GetMessage(); }
public sealed class Plugin : ISharpitePlugin
{
    public string Id => "smoke.plugin";
    public void ConfigureServices(IServiceCollection services, IConfigurationSection configuration)
    {
        services.AddSingleton<IPluginGreeting, Greeting>();
        services.AddSingleton<IHostedService, Lifetime>();
    }
}
public sealed class Greeting : IPluginGreeting { public string GetMessage() => "hello from installed plugin"; }
public sealed class Lifetime : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) { Console.WriteLine("PLUGIN START"); return Task.CompletedTask; }
    public Task StopAsync(CancellationToken cancellationToken) { Console.WriteLine("PLUGIN STOP"); return Task.CompletedTask; }
}
'@
dotnet pack "$plugin/Plugin.csproj" -o $feed --configfile "$scratch/NuGet.Config" -p:UseSharedCompilation=false
$definition = Get-ChildItem -LiteralPath $source -Filter '*.csproj' -File | Select-Object -First 1
if (!$definition) { throw 'Starter project not found.' }
. "$root/eng/smoke.ps1"
foreach ($expose in @($false, $true)) {
    $name = if ($expose) { 'exposed' } else { 'private' }
    $app = "$scratch/$name"
    New-Item -ItemType Directory -Path "$app/backend", "$app/frontend" | Out-Null
    [xml] $projectXml = Get-Content -LiteralPath $definition.FullName -Raw
    $group = $projectXml.CreateElement('ItemGroup')
    $reference = $projectXml.CreateElement('PackageReference')
    $reference.SetAttribute('Include', 'Sharpite.SmokePlugin')
    $reference.SetAttribute('Version', '1.0.0')
    [void] $group.AppendChild($reference)
    [void] $projectXml.Project.AppendChild($group)
    $projectXml.Save("$app/Consumer.csproj")
    $exposure = if ($expose) { '.Expose<IPluginGreeting>()' } else { '' }
    Set-Content "$app/backend/Program.cs" @"
using Sharpite;
using SmokePlugin;
using System.Runtime.InteropServices;
if (Environment.GetEnvironmentVariable("SHARPITE_EXPECT_X86") == "1" &&
    RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException("The installed plugin consumer must run in an x86 process.");

using var app = SharpiteApp.CreateBuilder(args)
    .UsePlugin(new Plugin())
    $exposure
    .Expose<Finish, Finish>()
    .Build();
app.Run();
public sealed class Finish(SharpiteApp app)
{
    public void Complete(bool passed)
    {
        Environment.ExitCode = passed ? 0 : 1;
        Console.WriteLine(passed ? "PASS: installed plugin call" : "FAIL: installed plugin call");
        app.Quit();
    }
}
"@
    Set-Content "$app/frontend/index.html" '<!doctype html><meta charset="utf-8"><script type="module" src="./verify.js"></script>'
    if ($expose) {
        Set-Content "$app/frontend/verify.js" @'
import { pluginGreeting, finish } from './sharpite/bindings.js';
await finish.complete(await pluginGreeting.getMessage() === 'hello from installed plugin');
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
    if ($declarations.Contains('pluginGreeting') -ne $expose) { throw "Unexpected plugin bindings in $name consumer." }
    $lines = if ($WindowsX86) {
        @(Invoke-SharpiteSmoke "$app/published/Consumer.exe" @() -TraceChromium -Environment @{ SHARPITE_EXPECT_X86 = '1' })
    } else {
        @(Invoke-SharpiteSmoke dotnet @('run', '--project', "$app/Consumer.csproj", '--no-build') -TraceChromium)
    }
    if ($lines -cnotcontains 'PLUGIN START' -or $lines -cnotcontains 'PLUGIN STOP') {
        throw "Plugin lifecycle did not complete in $name consumer: $($lines -join [Environment]::NewLine)"
    }
    $lines | Write-Host
}
Write-Host "PASS: installed plugin exposure and lifecycle ($scratch)"
