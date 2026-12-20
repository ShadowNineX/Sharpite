#Requires -Version 7.3
param([switch] $Desktop, [switch] $Chromium, [switch] $PublishAot)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/..").Path
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/desktop-arguments-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null

# Compile the recipe directly so its parser and binding cannot drift from the documentation.
$guide = Get-Content -Raw -LiteralPath "$root/docs/src/content/reference/tooling.md"
$recipe = [regex]::Match($guide, '(?sm)^## Parse desktop application arguments\r?\n.*?^```csharp\r?\n(?<code>.*?)^```\s*$')
if (!$recipe.Success) { throw 'The typed desktop arguments recipe is missing.' }
$page = [regex]::Match($guide.Substring($recipe.Index + $recipe.Length), '(?sm)^```html\r?\n(?<html>.*?)^```\s*$')
if (!$page.Success) { throw 'The typed desktop arguments page is missing.' }
$source = $recipe.Groups['code'].Value.Replace('org.example.launch-settings', "org.sharpite.probe.$id")
if ($Chromium) {
    $buildCall = '    .Build();'
    if (!$source.Contains($buildCall)) { throw 'The launch recipe builder call has changed.' }
    $source = $source.Replace($buildCall, "    .UseBackend(WebViewBackend.Chromium)`n$buildCall")
}
Set-Content -LiteralPath "$probe/Program.cs" ($source + @'

/// <summary>Reports the frontend's receipt of the typed settings to the smoke test.</summary>
public static class Probe
{
    /// <summary>Writes the typed settings and the result of requesting the raw argument grant.</summary>
    [JsFunction]
    public static void RecordLaunch(LaunchOptions options, bool rawDenied)
    {
        var directory = Environment.GetEnvironmentVariable("SHARPITE_DESKTOP_ARGUMENTS_PROBE")!;
        var report = options.Preview ? "forwarded" : "initial";
        File.WriteAllText(Path.Combine(directory, report), $"{options.ZoomPercent},{options.Compact},{options.Preview},{rawDenied}");
    }
}
'@)
Set-Content -LiteralPath "$probe/DesktopArgumentsProbe.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="System.CommandLine" Version="3.0.0" />
    <ProjectReference Include="../../src/Sharpite/Sharpite.csproj" />
  </ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content -LiteralPath "$probe/frontend/index.html" ($page.Groups['html'].Value + @'

<script type="module">
import { desktop, recordLaunch } from '/sharpite/bindings.js';
let rawDenied = false;
try { await desktop.activation.getInitialArguments(); }
catch (error) { rawDenied = error.message === 'forbidden'; }
const output = document.querySelector('output');
while (!output.textContent) await new Promise(resolve => setTimeout(resolve, 50));
await recordLaunch(JSON.parse(output.textContent), rawDenied);
for (let attempt = 0; attempt < 300; attempt++) {
  document.querySelector('button').click();
  await new Promise(resolve => setTimeout(resolve, 50));
  const options = JSON.parse(output.textContent);
  if (options.preview) { await recordLaunch(options, rawDenied); break; }
}
</script>
'@)

$build = Join-Path $probe 'build'
$runner = Join-Path $build 'bin/Sharpite.Cli/release/Sharpite.Cli.dll'
$generator = Join-Path $build 'bin/Sharpite.Generator/release/Sharpite.Generator.dll'
$project = Join-Path $probe 'DesktopArgumentsProbe.csproj'
$options = @('-c', 'Release', '--artifacts-path', $build, '-m:1', '-p:UseSharedCompilation=false',
    "-p:_SpRunner=$runner", "-p:_SpGenerator=$generator", '-v:q')
if ($Chromium) { $options += '-p:SharpiteBundleChromium=true' }
$suffix = if ($IsWindows) { '.exe' } else { '' }
if ($PublishAot) {
    $published = Join-Path $probe 'publish'
    dotnet publish $project @options -p:PublishAot=true -p:JsonSerializerIsReflectionEnabledByDefault=false -o $published
    $appHost = Join-Path $published "DesktopArgumentsProbe$suffix"
} else {
    dotnet build $project @options
    $appHost = Join-Path $build "bin/DesktopArgumentsProbe/release/DesktopArgumentsProbe$suffix"
}
$bindings = Get-ChildItem -LiteralPath (Join-Path $build 'obj/DesktopArgumentsProbe') -Recurse -Filter bindings.d.ts
$signature = 'getLaunchOptions\(\): Promise<\{ "zoomPercent": number; "compact": boolean; "preview": boolean \}>'
if (!$bindings -or !(Select-String -LiteralPath $bindings.FullName -Quiet $signature)) {
    throw 'The generated client is missing the typed launch settings binding.'
}

function Start-Probe([string[]] $Tokens) {
    $start = [Diagnostics.ProcessStartInfo]::new($appHost)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['SHARPITE_DESKTOP_ARGUMENTS_PROBE'] = $probe
    foreach ($token in $Tokens) { $start.ArgumentList.Add($token) }
    [Diagnostics.Process]::Start($start)
}

function Complete-Probe($Process, [int] $Expected, [string] $OutputPattern) {
    $stdout = $Process.StandardOutput.ReadToEndAsync()
    $stderr = $Process.StandardError.ReadToEndAsync()
    try {
        if (!$Process.WaitForExit(15000)) { $Process.Kill($true); throw 'The desktop arguments probe did not exit.' }
        $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        if ($Process.ExitCode -ne $Expected -or ($OutputPattern -and $output -notmatch $OutputPattern)) {
            throw "Unexpected probe exit code $($Process.ExitCode) or output: $output"
        }
    } finally { $Process.Dispose() }
}

function Check-Report($Primary, [string] $Name, [string] $Expected) {
    $path = Join-Path $probe $Name
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        if ($Primary.HasExited) { throw 'The primary probe exited before reporting its settings.' }
        if ((Test-Path -LiteralPath $path) -and (Get-Content -Raw -LiteralPath $path) -eq $Expected) { return }
        Start-Sleep -Milliseconds 50
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The WebView did not report the expected $Name settings."
}

Complete-Probe (Start-Probe @('preview', '--help')) 0 '--zoom'
Complete-Probe (Start-Probe @('--version')) 0 '\d+\.\d+\.\d+'
Complete-Probe (Start-Probe @('preview', '--zoom', '300')) 1 'Use a zoom from 50 to 200'
Complete-Probe (Start-Probe @('--zoom', 'abc')) 1 'Use a whole number for zoom'
$response = Join-Path $probe 'args.txt'
Set-Content -LiteralPath $response '--zoom 125'
Complete-Probe (Start-Probe @("@$response")) 1 'args.txt'
Write-Output 'PASS: compiled launch recipe, typed binding, subcommand help, version, range and type validation, and response-file rejection.'

if ($Desktop) {
    $primary = Start-Probe @()
    $stdout = $primary.StandardOutput.ReadToEndAsync()
    $stderr = $primary.StandardError.ReadToEndAsync()
    try {
        Check-Report $primary 'initial' '100,False,False,True'
        Complete-Probe (Start-Probe @('show', '-z', '125', '-c')) 0
        Check-Report $primary 'forwarded' '125,True,True,True'
        Write-Output 'PASS: WebView received defaults and forwarded alias, flag and subcommand settings. Raw argument access was denied.'
    } catch {
        if ($primary.HasExited) { Write-Output ($stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()) }
        throw
    } finally {
        if (!$primary.HasExited -and (!$primary.CloseMainWindow() -or !$primary.WaitForExit(5000))) { $primary.Kill($true) }
        $primary.Dispose()
    }
}
