#Requires -Version 7.3
param([Parameter(Mandatory)][string] $Project, [Parameter(Mandatory)][string] $Version, [switch] $WindowsX86)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($WindowsX86 -and !$IsWindows) { throw '-WindowsX86 requires Windows.' }
$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = (Resolve-Path -LiteralPath $Project).Path
$parent = Split-Path $source -Parent
$scratch = Join-Path $parent ('StoreProbe-' + [Guid]::NewGuid().ToString('N'))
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
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Sharpite;

var identity = args[0];
Probe.Second = args[1] == "reopen";
if (args.Contains("--expect-x86"))
{
    if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X86 || Environment.Is64BitProcess)
        throw new PlatformNotSupportedException($"Expected Windows x86, got {RuntimeInformation.RuntimeIdentifier}.");
    Console.WriteLine($"Windows x86 store probe running as {RuntimeInformation.ProcessArchitecture}.");
}
Probe.Path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
    Environment.SpecialFolderOption.DoNotVerify), "Sharpite", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))),
    "stores", "store-settings.json");
if (Probe.Second && (!File.Exists(Probe.Path) || !File.ReadAllText(Probe.Path).StartsWith("probe:", StringComparison.Ordinal)))
    throw new InvalidOperationException("The previous clean shutdown did not save encoded store bytes.");
var codec = new StoreCodec(
    json => { Interlocked.Increment(ref Probe.Encoded); return Encoding.UTF8.GetBytes("probe:" + Convert.ToBase64String(json.Span)); },
    bytes => { Interlocked.Increment(ref Probe.Decoded); var text = Encoding.UTF8.GetString(bytes.Span);
        if (!text.StartsWith("probe:", StringComparison.Ordinal)) throw new InvalidDataException();
        return Convert.FromBase64String(text[6..]); });
Environment.ExitCode = 1;
using var app = SharpiteApp.CreateBuilder([]).Identity(identity, "Installed store probe")
    .AddStore("settings", new JsonStoreOptions { Codec = codec, AutoSaveDelay = null })
    .AddStore("hidden")
    .MainWindow(window => window.AllowStore("settings"))
    .Window("preview", window => window.Navigate("/preview.html").AllowStore("settings", JsonStoreAccess.Read))
    .Build();
Probe.App = app;
app.Run();

public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static bool Second;
    internal static string Path = "";
    internal static int Encoded, Decoded;
    private static readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly ConcurrentDictionary<string, bool> results = new();
    private static int completed;
    [JsFunction] public static bool Reopening() => Second;
    [JsFunction] public static void SignalReady() => ready.TrySetResult();
    [JsFunction] public static Task WaitReady() => ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
    [JsFunction] public static void Complete(string window, bool passed)
    {
        results[window] = passed;
        if (results.Count != 2 || Interlocked.Exchange(ref completed, 1) != 0) return;
        bool ok = results.TryGetValue("main", out bool first) && first && results.TryGetValue("preview", out bool second) && second &&
            (Second ? Decoded > 0 : Encoded > 0 && !File.Exists(Path));
        Environment.ExitCode = ok ? 0 : 1;
        Console.WriteLine(ok ? "PASS: installed codec store and window permissions" : "FAIL: installed codec store and window permissions");
        App.Quit();
    }
}
'@
Set-Content "$scratch/frontend/index.html" '<!doctype html><meta charset="utf-8"><body data-window="main"><script type="module" src="./verify.js"></script>'
Set-Content "$scratch/frontend/preview.html" '<!doctype html><meta charset="utf-8"><body data-window="preview"><script type="module" src="./verify.js"></script>'
Set-Content "$scratch/frontend/verify.js" @'
import { desktop, reopening, signalReady, waitReady, complete } from './sharpite/bindings.js';
const name = document.body.dataset.window;
let ok = false;
try {
  const denied = promise => promise.then(() => false, error => error.message === 'forbidden');
  const reopened = await reopening();
  if (name === 'main') {
    if (!reopened) await desktop.stores.write('settings', 'message', 'shared-value');
    if (await desktop.stores.read('settings', 'message') !== 'shared-value') throw new Error('main value mismatch');
    await signalReady();
  } else {
    await waitReady();
    if (await desktop.stores.read('settings', 'message') !== 'shared-value') throw new Error('preview value mismatch');
    if (!(await denied(desktop.stores.write('settings', 'message', 'denied')))) throw new Error('read-only window wrote');
  }
  if (!(await denied(desktop.stores.read('hidden', 'message')))) throw new Error('ungranted store was read');
  ok = true;
} catch (error) { console.error(error); }
await complete(name, ok);
'@
. "$root/eng/smoke.ps1"
$identity = 'org.sharpite.storeprobe.' + [Guid]::NewGuid().ToString('N')
if ($WindowsX86) {
    $output = Join-Path $scratch 'published'
    dotnet publish $consumer -r win-x86 -c Release --self-contained true -o $output `
        --configfile "$parent/NuGet.Config" -p:UseSharedCompilation=false
    $executable = Join-Path $output ([IO.Path]::GetFileNameWithoutExtension($definition.Name) + '.exe')
    Invoke-SharpiteSmoke $executable @($identity, 'first', '--expect-x86')
    Invoke-SharpiteSmoke $executable @($identity, 'reopen', '--expect-x86')
    Write-Host "PASS: installed Windows x86 store codec persistence and permissions ($scratch, candidate $Version)"
} else {
    dotnet build $consumer --configfile "$parent/NuGet.Config" -p:UseSharedCompilation=false
    Invoke-SharpiteSmoke dotnet @('run', '--project', $consumer, '--no-build', '--', $identity, 'first')
    Invoke-SharpiteSmoke dotnet @('run', '--project', $consumer, '--no-build', '--', $identity, 'reopen')
    Write-Host "PASS: installed store codec persistence and permissions ($scratch, candidate $Version)"
}
