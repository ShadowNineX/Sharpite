#Requires -Version 7.3
param(
    [switch] $Desktop,
    [switch] $Chromium,
    [switch] $PublishAot,
    [switch] $Declarative,
    [ValidateSet('win-x86')] [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($RuntimeIdentifier -and (!$IsWindows -or $Chromium -or $PublishAot -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64')) {
    throw 'The win-x86 fixture requires managed WebView2 publishing and an x64 Windows host for WOW64.'
}
$root = (Resolve-Path "$PSScriptRoot/..").Path
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/desktop-arguments-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null

# Compile the recipe directly so its parser and binding cannot drift from the documentation.
$guide = if ($Declarative) {
    Get-Content -Raw -LiteralPath "$root/docs/src/content/reference/cli-matches.md"
} else {
    Get-Content -Raw -LiteralPath "$root/docs/src/content/reference/tooling.md"
}
$recipePattern = '^```csharp\r?\n(?<code>.*?)^```\s*$'
if (!$Declarative) { $recipePattern = '^## Parse desktop application arguments\r?\n.*?' + $recipePattern }
$recipe = [regex]::Match($guide, '(?sm)' + $recipePattern)
if (!$recipe.Success) { throw 'The desktop arguments recipe is missing.' }
$page = [regex]::Match($guide.Substring($recipe.Index + $recipe.Length), '(?sm)^```html\r?\n(?<html>.*?)^```\s*$')
if (!$page.Success) { throw 'The desktop arguments page is missing.' }
$source = $recipe.Groups['code'].Value.Replace('org.example.launch-settings', "org.sharpite.probe.$id")
if ($Declarative) {
    $schema = [regex]::Match($guide, '(?sm)^```json\r?\n(?<json>.*?)^```\s*$')
    if (!$schema.Success) { throw 'The declarative arguments schema is missing.' }
    Set-Content -LiteralPath "$probe/app-cli.json" $schema.Groups['json'].Value
    if ($Desktop) {
        $grant = '["getCliMatches"]'
        $buildCall = '    .Build();'
        if (!$source.Contains($grant) -or !$source.Contains($buildCall)) {
            throw 'The match permission or declarative builder call has changed.'
        }
        $source = $source.Replace($grant, '["getCliMatches","recordCliMatch"]')
        $source = $source.Replace($buildCall, @'
    .Window("ungranted", window => window.Navigate("/denied.html")
        .UseBindingPolicy(context => context.Operation == "invoke" && context.Command == "recordCliDenied"))
    .Build();
'@)
    }
}
if ($RuntimeIdentifier) {
    $startup = 'var (initial, exitCode) = ParseLaunch(args);'
    if (!$source.Contains($startup)) { throw 'The launch recipe entry point has changed.' }
    $source = $source.Replace($startup, @'
if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture !=
        System.Runtime.InteropServices.Architecture.X86 ||
    System.Runtime.InteropServices.RuntimeInformation.OSArchitecture !=
        System.Runtime.InteropServices.Architecture.X64)
{
    throw new InvalidOperationException("The arguments fixture must run as x86 under WOW64.");
}
Console.WriteLine("Architecture: X86 process on X64 Windows");
var (initial, exitCode) = ParseLaunch(args);
'@)
}
if ($Chromium) {
    $buildCall = '    .Build();'
    if (!$source.Contains($buildCall)) { throw 'The launch recipe builder call has changed.' }
    $source = $source.Replace($buildCall, "    .UseBackend(WebViewBackend.Chromium)`n$buildCall")
}
if ($Declarative) {
    Set-Content -LiteralPath "$probe/Program.cs" ($source + @'

/// <summary>Records the declarative recipe's authorized and denied browser results.</summary>
public static class Probe
{
    private static string DirectoryPath => Environment.GetEnvironmentVariable("SHARPITE_DESKTOP_ARGUMENTS_PROBE")!;
    /// <summary>Reports only the generic values received by the granted window.</summary>
    [JsFunction]
    public static void RecordCliMatch(JsonElement matches, bool rawDenied)
    {
        var subcommand = matches.GetProperty("subcommand");
        var report = subcommand.ValueKind == JsonValueKind.Null ? "initial" :
            subcommand.GetProperty("matches").GetProperty("subcommand").ValueKind == JsonValueKind.Null ? "forwarded" : "nested";
        File.WriteAllText(Path.Combine(DirectoryPath, report), $"{rawDenied}:{matches.GetRawText()}");
    }
    /// <summary>Reports whether the separate peer was denied either argument route.</summary>
    [JsFunction]
    public static void RecordCliDenied(bool matchesDenied, bool rawDenied) =>
        File.WriteAllText(Path.Combine(DirectoryPath, "denied"), $"{matchesDenied},{rawDenied}");
}
'@)
} else {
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
}
Set-Content -LiteralPath "$probe/DesktopArgumentsProbe.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup>
    <None Update="app-cli.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
    <PackageReference Include="System.CommandLine" Version="3.0.0" />
    <ProjectReference Include="../../src/Sharpite/Sharpite.csproj" />
  </ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
if ($Declarative) {
    Set-Content -LiteralPath "$probe/frontend/index.html" ($page.Groups['html'].Value + @'

<script type="module">
import { desktop, recordCliMatch } from '/sharpite/bindings.js';
let rawDenied = false;
try { await desktop.activation.getInitialArguments(); }
catch (error) { rawDenied = error.message === 'forbidden'; }
const output = document.querySelector('#matches');
const refresh = document.querySelector('#refresh');
for (let attempt = 0; attempt < 300 && !output.textContent; attempt++)
  await new Promise(resolve => setTimeout(resolve, 50));
let last = output.textContent;
await recordCliMatch(JSON.parse(last), rawDenied);
for (let attempt = 0; attempt < 300; attempt++) {
  refresh.click();
  await new Promise(resolve => setTimeout(resolve, 50));
  if (output.textContent === last) continue;
  last = output.textContent;
  const matches = JSON.parse(output.textContent);
  await recordCliMatch(matches, rawDenied);
  if (matches.subcommand?.matches.subcommand) break;
}
</script>
'@)
    Set-Content -LiteralPath "$probe/frontend/denied.html" @'
<!doctype html>
<meta charset="utf-8">
<title>Ungranted match probe</title>
<script type="module">
import { desktop, getCliMatches, recordCliDenied } from '/sharpite/bindings.js';
async function forbidden(action) {
  try { await action(); return false; }
  catch (error) { return error.message === 'forbidden'; }
}
await recordCliDenied(await forbidden(getCliMatches), await forbidden(() => desktop.activation.getInitialArguments()));
</script>
'@
} else {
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
}

$build = Join-Path $probe 'build'
$runner = Join-Path $build 'bin/Sharpite.Cli/release/Sharpite.Cli.dll'
$generator = Join-Path $build 'bin/Sharpite.Generator/release/Sharpite.Generator.dll'
$project = Join-Path $probe 'DesktopArgumentsProbe.csproj'
$options = @('-c', 'Release', '--artifacts-path', $build, '-m:1', '-p:UseSharedCompilation=false',
    "-p:_SpRunner=$runner", "-p:_SpGenerator=$generator", '-v:q')
if ($Chromium) { $options += '-p:SharpiteBundleChromium=true' }
$suffix = if ($IsWindows) { '.exe' } else { '' }
if ($RuntimeIdentifier) {
    $published = Join-Path $probe 'publish'
    dotnet publish $project @options -r $RuntimeIdentifier --self-contained true -o $published
    $appHost = Join-Path $published "DesktopArgumentsProbe$suffix"
} elseif ($PublishAot) {
    $published = Join-Path $probe 'publish'
    dotnet publish $project @options -p:PublishAot=true -p:JsonSerializerIsReflectionEnabledByDefault=false -o $published
    $appHost = Join-Path $published "DesktopArgumentsProbe$suffix"
} else {
    dotnet build $project @options
    $appHost = Join-Path $build "bin/DesktopArgumentsProbe/release/DesktopArgumentsProbe$suffix"
}
$bindings = Get-ChildItem -LiteralPath (Join-Path $build 'obj/DesktopArgumentsProbe') -Recurse -Filter bindings.d.ts
$signature = if ($Declarative) { 'getCliMatches\(\): Promise<unknown>' } else {
    'getLaunchOptions\(\): Promise<\{ "zoomPercent": number; "compact": boolean; "preview": boolean \}>'
}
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
        if ($Process.ExitCode -ne $Expected -or ($OutputPattern -and $output -notmatch $OutputPattern) -or
            ($RuntimeIdentifier -and $output -notmatch '(?m)^Architecture: X86 process on X64 Windows\r?$')) {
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

Complete-Probe (Start-Probe @('--version')) 0 '\d+\.\d+\.\d+'
$response = Join-Path $probe 'args.txt'
if ($Declarative) {
    Complete-Probe (Start-Probe @('show', '--help')) 0 '--mode'
    Complete-Probe (Start-Probe @('show', 'review notes.txt', '--mode', 'invalid')) 1 'invalid'
    Complete-Probe (Start-Probe @('show')) 1 'file'
    Set-Content -LiteralPath $response '--verbose'
    Complete-Probe (Start-Probe @("@$response")) 1 'args.txt'
    Write-Output 'PASS: compiled declarative launch recipe, generic binding, subcommand help, version, choices, required positional and response-file rejection.'
} else {
    Complete-Probe (Start-Probe @('preview', '--help')) 0 '--zoom'
    Complete-Probe (Start-Probe @('preview', '--zoom', '300')) 1 'Use a zoom from 50 to 200'
    Complete-Probe (Start-Probe @('--zoom', 'abc')) 1 'Use a whole number for zoom'
    Set-Content -LiteralPath $response '--zoom 125'
    Complete-Probe (Start-Probe @("@$response")) 1 'args.txt'
    Write-Output 'PASS: compiled launch recipe, typed binding, subcommand help, version, range and type validation, and response-file rejection.'
}

if ($Desktop) {
    $primary = Start-Probe @()
    $stdout = $primary.StandardOutput.ReadToEndAsync()
    $stderr = $primary.StandardError.ReadToEndAsync()
    try {
        if ($Declarative) {
            Check-Report $primary 'initial' 'True:{"args":{"verbose":{"value":false,"occurrences":0},"tag":{"value":null,"occurrences":0}},"subcommand":null}'
            Check-Report $primary 'denied' 'True,True'
            Complete-Probe (Start-Probe @('show', 'review notes.txt', '-vv', '-t', 'draft', '-t', 'ready', '-m', 'quick')) 0
            Check-Report $primary 'forwarded' ('True:{"args":{"verbose":{"value":true,"occurrences":2},' +
                '"tag":{"value":["draft","ready"],"occurrences":2}},"subcommand":{"name":"open","matches":{"args":' +
                '{"file":{"value":"review notes.txt","occurrences":1},"mode":{"value":"quick","occurrences":1}},"subcommand":null}}}')
            Complete-Probe (Start-Probe @('open', 'review notes.txt', 'inspect', '-v')) 0
            Check-Report $primary 'nested' ('True:{"args":{"verbose":{"value":true,"occurrences":1},' +
                '"tag":{"value":null,"occurrences":0}},"subcommand":{"name":"open","matches":{"args":' +
                '{"file":{"value":"review notes.txt","occurrences":1},"mode":{"value":null,"occurrences":0}},' +
                '"subcommand":{"name":"inspect","matches":{"args":{},"subcommand":null}}}}}')
            Write-Output 'PASS: granted WebView received declarative matches and forwarded arguments; peer matches and both raw argument requests were denied.'
            if ($RuntimeIdentifier) {
                Write-Output 'PASS: self-contained win-x86 apphosts ran under WOW64 and exchanged the exact declarative match.'
            }
        } else {
            Check-Report $primary 'initial' '100,False,False,True'
            Complete-Probe (Start-Probe @('show', '-z', '125', '-c')) 0
            Check-Report $primary 'forwarded' '125,True,True,True'
            Write-Output 'PASS: WebView received defaults and forwarded alias, flag and subcommand settings. Raw argument access was denied.'
            if ($RuntimeIdentifier) {
                Write-Output 'PASS: self-contained win-x86 apphosts ran under WOW64 and exchanged the exact typed launch match.'
            }
        }
    } catch {
        if ($primary.HasExited) { Write-Output ($stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()) }
        throw
    } finally {
        if (!$primary.HasExited -and (!$primary.CloseMainWindow() -or !$primary.WaitForExit(5000))) { $primary.Kill($true) }
        $primary.Dispose()
    }
}
