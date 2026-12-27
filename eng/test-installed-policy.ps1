#Requires -Version 7.3
param([Parameter(Mandatory)][string] $Project, [Parameter(Mandatory)][string] $Version, [switch] $WindowsX86)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($WindowsX86 -and !$IsWindows) { throw '-WindowsX86 requires Windows.' }
$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = (Resolve-Path -LiteralPath $Project).Path
$parent = Split-Path $source -Parent
$scratch = Join-Path $parent ('PolicyProbe-' + [Guid]::NewGuid().ToString('N'))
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
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sharpite;

if (Environment.GetEnvironmentVariable("SHARPITE_EXPECT_X86") == "1" &&
    RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException($"Expected an x86 policy consumer, got {RuntimeInformation.ProcessArchitecture}.");

Environment.ExitCode = 1;
using var app = SharpiteApp.CreateBuilder(args)
    .MainWindow(window => window.UseBindingPolicy(Probe.Authorize))
    .Window("other", window => window.Navigate("/other.html").UseBindingPolicy(Probe.Authorize))
    .Build();
Probe.App = app;
app.Run();

public static class Probe
{
    internal static SharpiteApp App = null!;
    private static int reads, streams, completing;
    private static readonly ConcurrentDictionary<string, bool> results = new();
    private static readonly ConcurrentDictionary<string, byte> revoked = new();
    private static readonly ConcurrentDictionary<string, TaskCompletionSource> finished = new();
    private static readonly BindingCapabilities Policy = BindingCapabilities.FromJson("""
        {"version":1,"capabilities":[
          {"id":"shared","windows":["main","other"],"origins":["https://sharpite.localhost","sharpite://localhost"],
           "platforms":["windows","macos","linux"],"permissions":["run","feed"]},
          {"id":"limited","windows":["other"],"origins":["https://sharpite.localhost","sharpite://localhost"],
           "platforms":["windows","macos","linux"],"permissions":["deny-preview"]}
        ]}
        """, """
        {"version":1,"permissions":[
          {"id":"run","effect":"allow","operation":"invoke","commands":["read","revoke","complete","preview"]},
          {"id":"deny-preview","effect":"deny","operation":"invoke","commands":["preview"]},
          {"id":"feed","effect":"allow","operation":"stream","commands":["feed"]}
        ]}
        """);
    internal static bool Authorize(BindingPolicyContext context)
    {
        if (!Policy.Allows(context)) return false;
        if (context.Command == "read" && revoked.ContainsKey(context.WindowName)) return false;
        return context.Omitted is null && context.Arguments is { } args && args.GetArrayLength() > 0 &&
            args[0].ValueKind == System.Text.Json.JsonValueKind.String && args[0].GetString() == context.WindowName;
    }
    [JsFunction]
    public static string Read(string scope) { Interlocked.Increment(ref reads); return scope; }
    [JsFunction]
    public static string Preview(string scope) => scope;
    [JsFunction]
    public static void Revoke(string scope) => revoked[scope] = 0;
    [JsFunction]
    public static async IAsyncEnumerable<string> Feed(string scope, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref streams);
        var stopped = finished.GetOrAdd(scope, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        try { yield return scope; await Task.Delay(Timeout.Infinite, cancellationToken); }
        finally { stopped.TrySetResult(); }
    }
    [JsFunction]
    public static async Task Complete(string scope, bool ok)
    {
        results[scope] = ok;
        if (results.Count != 2 || Interlocked.Exchange(ref completing, 1) != 0) return;
        var pass = false;
        try
        {
            await Task.WhenAll(finished.GetOrAdd("main", _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task,
                finished.GetOrAdd("other", _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task).WaitAsync(TimeSpan.FromSeconds(10));
            pass = results.TryGetValue("main", out var main) && main && results.TryGetValue("other", out var other) && other && reads == 2 && streams == 2;
        }
        catch (TimeoutException) { }
        Environment.ExitCode = pass ? 0 : 1;
        Console.WriteLine(pass ? "PASS: installed binding policy in two webviews" : $"FAIL: binding policy reads={reads} streams={streams}");
        App.Quit();
    }
}
'@
Set-Content "$scratch/frontend/index.html" '<!doctype html><meta charset="utf-8"><body data-scope="main"><script type="module" src="./verify.js"></script>'
Set-Content "$scratch/frontend/other.html" '<!doctype html><meta charset="utf-8"><body data-scope="other"><script type="module" src="./verify.js"></script>'
Set-Content "$scratch/frontend/verify.js" @'
import { read, feed, preview, revoke, complete } from './sharpite/bindings.js';
const scope = document.body.dataset.scope;
const other = scope === 'main' ? 'other' : 'main';
let ok = false;
try {
  const denied = promise => promise.then(() => false, error => error.message === 'forbidden');
  if (scope === 'main' ? await preview(scope) !== scope : !(await denied(preview(scope)))) throw new Error('manifest denial failed');
  if (await read(scope) !== scope || !(await denied(read(other)))) throw new Error('call policy failed');
  const blocked = feed(other);
  if (!(await denied(blocked.next()))) throw new Error('stream policy failed');
  const allowed = feed(scope);
  const first = await allowed.next();
  if (first.done || first.value !== scope) throw new Error('allowed stream failed');
  await allowed.return();
  await revoke(scope);
  if (!(await denied(read(scope)))) throw new Error('policy revocation failed');
  ok = true;
} catch (error) { console.error(error); }
await complete(scope, ok);
'@
. "$root/eng/smoke.ps1"
if ($WindowsX86) {
    $output = Join-Path $scratch 'published'
    dotnet publish $consumer -r win-x86 -c Release --self-contained true -o $output --configfile "$parent/NuGet.Config" -p:UseSharedCompilation=false
    Invoke-SharpiteSmoke (Join-Path $output "$($definition.BaseName).exe") @() -Environment @{ SHARPITE_EXPECT_X86 = '1' }
} else {
    dotnet build $consumer --configfile "$parent/NuGet.Config" -p:UseSharedCompilation=false
    Invoke-SharpiteSmoke dotnet @('run', '--project', $consumer, '--no-build')
}
Write-Host "PASS: installed policy fixture ($scratch, candidate $Version)"
