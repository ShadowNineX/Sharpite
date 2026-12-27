#Requires -Version 7.3
param([Parameter(Mandatory)][string] $Project, [Parameter(Mandatory)][string] $Version, [switch] $WindowsX86)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($WindowsX86 -and !$IsWindows) { throw '-WindowsX86 requires Windows.' }
$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = (Resolve-Path -LiteralPath $Project).Path
$parent = Split-Path $source -Parent
$scratch = Join-Path $parent ('IsolationProbe-' + [Guid]::NewGuid().ToString('N'))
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
New-Item -ItemType Directory -Path "$scratch/backend", "$scratch/frontend" -Force | Out-Null
Set-Content "$scratch/backend/Program.cs" @'
using System.Runtime.InteropServices;
using System.Text.Json;
using Sharpite;

if (Environment.GetEnvironmentVariable("SHARPITE_EXPECT_X86") == "1" &&
    RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException($"Expected an x86 isolation process, got {RuntimeInformation.ProcessArchitecture}.");

if (args is ["--incomplete"])
{
    using var output = Console.OpenStandardOutput();
    output.WriteByte(12);
    output.Flush();
    Thread.Sleep(TimeSpan.FromMinutes(1));
    return 1;
}

if (args is ["--filter"])
{
    var session = Guid.NewGuid().ToString("N");
    return IpcIsolation.Run(m =>
    {
        if (m.WindowName != "main" || m.SourceOrigin is not ("sharpite://localhost" or "https://sharpite.localhost"))
            return IpcDecision.Deny;
        return m.Command switch
        {
            "sanitize" when m.Data is { } data && data[0].GetString() == "page" =>
                IpcDecision.Replace(JsonElement.Parse($"[\"{session}\"]")),
            "policy" => IpcDecision.Replace(JsonElement.Parse("[\"denied\"]")),
            "crash" => throw new InvalidOperationException("worker fixture"),
            "finish" or "check" or "stream" => IpcDecision.Allow,
            _ => IpcDecision.Deny
        };
    });
}

var partial = args is ["--test-timeout"];
var mode = partial ? "--incomplete" : "--filter";
var host = Environment.ProcessPath!;
string[] workerArgs = Path.GetFileNameWithoutExtension(host) == "dotnet"
    ? [Path.GetFullPath(Environment.GetCommandLineArgs()[0]), mode] : [mode];
var started = System.Diagnostics.Stopwatch.StartNew();
using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.AllowDesktop(DesktopAccess.OsInfo)
        .UseIpcIsolation(host, workerArgs)
        .UseBindingPolicy(c => c.Command != "policy" || c.Arguments is { } data && data[0].GetString() != "denied"))
    .Build();
app.Error += error =>
{
    if (error is { Source: "isolation", WindowName: "main" } && Probe.Safe &&
        (partial ? started.Elapsed.TotalSeconds is >= 9 and < 35 : Probe.Finished))
    {
        Probe.Passed = true;
        Console.WriteLine(partial ? "PASS: unfinished IPC response timed out" :
            "PASS: isolated mutation, denial, stream, document retirement and worker failure");
    }
    app.Quit();
};
app.Run();
return Probe.Passed && Probe.Safe ? 0 : 1;

public static class Probe
{
    internal static volatile bool Finished, Passed;
    internal static volatile bool Safe = true;
    private static string? first;
    [JsFunction] public static string Sanitize(string value) => value;
    [JsFunction] public static void Policy(string value) => Safe = false;
    [JsFunction] public static void Rejected() => Safe = false;
    [JsFunction] public static void Crash() => Safe = false;
    [JsFunction] public static bool Check(string value, bool reloaded)
    {
        if (!Guid.TryParseExact(value, "N", out _)) return false;
        if (reloaded) return first is not null && first != value;
        first = value;
        return true;
    }
    [JsFunction] public static async IAsyncEnumerable<string> Stream()
    {
        yield return "first";
        await Task.Yield();
        yield return "second";
    }
    [JsFunction] public static void Finish(bool ok) => Finished = ok;
}
'@
Set-Content "$scratch/frontend/index.html" '<!doctype html><meta charset="utf-8"><script type="module" src="./verify.js"></script>'
Set-Content "$scratch/frontend/verify.js" @'
import { check, sanitize, rejected, policy, stream, finish, crash, desktop } from './sharpite/bindings.js';
const denied = promise => promise.then(() => false, error => error.message === 'forbidden');
try {
  const reloaded = location.search === '?second';
  const id = await sanitize('page');
  if (!(await check(id, reloaded))) throw new Error('missing isolated payload or stale worker');
  if (!(await denied(rejected())) || !(await denied(policy('initial'))) || !(await denied(desktop.os.getInfo())))
    throw new Error('denial failed');
  const items = [];
  for await (const item of stream()) items.push(item);
  if (items.join(',') !== 'first,second') throw new Error('stream order');
  if (reloaded) {
    await finish(true);
    await denied(crash());
  } else location.replace('./index.html?second');
} catch (error) {
  console.error(error);
  await finish(false);
  await denied(crash());
}
'@
. "$root/eng/smoke.ps1"
if ($WindowsX86) {
    $output = Join-Path $scratch 'published'
    dotnet publish $consumer -r win-x86 -c Release --self-contained true -o $output --configfile "$parent/NuGet.Config" -p:UseSharedCompilation=false
    $exe = Join-Path $output "$($definition.BaseName).exe"
    $architecture = @{ SHARPITE_EXPECT_X86 = '1' }
    Invoke-SharpiteSmoke $exe @() -TimeoutSeconds 45 -Environment $architecture
    Invoke-SharpiteSmoke $exe @('--test-timeout') -TimeoutSeconds 45 -Environment $architecture
} else {
    dotnet build $consumer --configfile "$parent/NuGet.Config" -p:UseSharedCompilation=false
    $exe = Join-Path "$scratch/bin/Debug/net11.0" ($definition.BaseName + $(if ($IsWindows) { '.exe' } else { '' }))
    Invoke-SharpiteSmoke $exe @() -TimeoutSeconds 45
    Invoke-SharpiteSmoke dotnet @("$scratch/bin/Debug/net11.0/$($definition.BaseName).dll", '--test-timeout') -TimeoutSeconds 45
}
Write-Host "PASS: installed IPC isolation ($scratch, candidate $Version)"
