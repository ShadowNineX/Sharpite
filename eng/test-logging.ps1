#Requires -Version 7.3
param(
    [switch] $Chromium,
    [ValidateSet('win-x86')] [string] $RuntimeIdentifier,
    [string] $NativeAdapterDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($RuntimeIdentifier -and (!$IsWindows -or $Chromium -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64')) {
    throw 'The win-x86 logging fixture requires Windows WebView2 under WOW64.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/logging-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/LoggingProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sharpite;
using Sharpite.Samples;

bool expectX86 = args.Contains("--expect-rid=win-x86", StringComparer.Ordinal);
if (expectX86 && (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X86 ||
    RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.RuntimeIdentifier != "win-x86"))
    throw new PlatformNotSupportedException($"Expected win-x86 under WOW64, got {RuntimeInformation.RuntimeIdentifier} " +
        $"({RuntimeInformation.ProcessArchitecture} process on {RuntimeInformation.OSArchitecture} Windows).");

var id = Guid.NewGuid().ToString("N");
var file = Path.Combine(AppContext.BaseDirectory, "log-probe-" + id + ".jsonl");
var textFile = Path.Combine(AppContext.BaseDirectory, "log-probe-" + id + ".txt");
var selectedFile = Path.Combine(AppContext.BaseDirectory, "log-selected-" + id + ".jsonl");
const string previousSession = "Previous session\n";
File.WriteAllText(textFile, previousSession);
var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.logging." + id, "Logging probe")
    .ForwardLogsToWebViews(LogLevel.Trace).AddLogFile(file, LogLevel.Trace)
    .AddConfiguredLogFile(textFile, new FileLogOptions
    {
        Format = FileLogFormat.Text,
        OpenStrategy = FileLogOpenStrategy.Rotate,
        Rotation = FileLogRotation.KeepAll,
        TextFormatter = entry => $"{entry.Level}|{entry.Category}|{entry.Message}"
    })
    .AddConfiguredLogFile(selectedFile, new FileLogOptions
    {
        Filter = entry => entry.Category == "Sharpite.Frontend" &&
            entry.Fields.TryGetValue("project", out var value) && value == "sample"
    })
    .CaptureFrontendErrors().MainWindow(w => w.Profile("logging").AllowDesktop(DesktopAccess.LogRead | DesktopAccess.LogWrite));
builder.Logging.SetMinimumLevel(LogLevel.Trace);
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter("Sharpite.Frontend", LogLevel.Information);
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
var app = builder.Build();
Probe.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LoggingProbe.Backend");
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 25, error =>
{
    if (error is null) Environment.ExitCode = 0;
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("the logging checks");
try { app.Run(); }
finally { app.Dispose(); }
if (Environment.ExitCode != 0) return;
Environment.ExitCode = 1;
var entries = File.ReadLines(file).Select(line => JsonSerializer.Deserialize<JsonElement>(line, ProbeJson.Default.JsonElement)).ToArray();
string Text(JsonElement entry) => entry.GetProperty("message").GetString()!;
if (entries.Any(entry => Text(entry).StartsWith("Filtered", StringComparison.Ordinal)) ||
    !entries.Any(entry => Text(entry) == "Backend after detach") ||
    !entries.Any(entry => Text(entry) == "Frontend loaded {literal}" && entry.GetProperty("fields").GetProperty("project").GetString() == "sample"))
    throw new InvalidOperationException("The persisted logs did not contain the expected records.");
Console.WriteLine("OK: the local JSON Lines file contains frontend and host entries after shutdown");
var selected = File.ReadLines(selectedFile).Select(line => JsonSerializer.Deserialize<JsonElement>(line, ProbeJson.Default.JsonElement)).Single();
if (Text(selected) != "Frontend loaded {literal}")
    throw new InvalidOperationException("The selected destination did not apply its own filter.");
Console.WriteLine("PASS: file destination filter accepted only the matching frontend record");
var archives = Directory.EnumerateFiles(AppContext.BaseDirectory, Path.GetFileName(textFile) + ".*")
    .Where(path => path != textFile && path != textFile + ".lock").ToArray();
var lines = File.ReadAllLines(textFile);
if (archives.Length != 1 || File.ReadAllText(archives[0]) != previousSession ||
    lines.Contains(previousSession.TrimEnd()) ||
    !lines.Contains("warn|LoggingProbe.Backend|Backend after detach") ||
    !lines.Contains("info|Sharpite.Frontend|Frontend loaded {literal}"))
    throw new InvalidOperationException("The rotating text destination did not preserve the previous session and format the current logs.");
Console.WriteLine("PASS: file logging rotated the previous session and persisted formatted host and frontend records");
Console.WriteLine("PASS: frontend logging, filtering, structured metadata, live delivery, detach and local persistence");
if (expectX86) Console.WriteLine("PASS: win-x86 WebView2 logging fixture ran under WOW64");
Environment.ExitCode = 0;

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonElement))]
internal partial class ProbeJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>Emits fixture records and receives the browser's smoke test result.</summary>
public static class Probe
{
    internal static ILogger Logger = null!;
    internal static SmokeTest Smoke = null!;
    /// <summary>Submits a record from a C# service.</summary>
    [JsFunction] public static void Backend(bool attached) => Logger.LogWarning(new EventId(41, "BackendMarker"),
        attached ? "Backend while attached" : "Backend after detach");
    /// <summary>Reports a completed check.</summary>
    [JsFunction] public static void Checkpoint(string message) => Console.WriteLine(message);
    /// <summary>Completes the webview interaction.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Sharpite logging probe<script type="module">
import {desktop, backend, checkpoint, finish} from './sharpite/bindings.js';
const records = [];
const off = desktop.log.onEntry(entry => records.push(entry));
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
function verify(ok, reason) { if (!ok) throw new Error(reason); }
async function find(message) {
  for (let attempt = 0; attempt < 80; attempt++) {
    const record = records.find(entry => entry.message === message);
    if (record) return record;
    await wait(25);
  }
  throw new Error('Missing live log entry: ' + message);
}
try {
  await backend(true);
  const host = await find('Backend while attached');
  verify(host.category === 'LoggingProbe.Backend' && host.level === 'warn' &&
    host.eventId === 41 && host.eventName === 'BackendMarker' && !Number.isNaN(Date.parse(host.timestamp)), 'Invalid host log metadata.');
  await desktop.log.debug('Filtered debug record');
  await desktop.log.info('Frontend loaded {literal}', {file: 'main.ts', line: 42, keyValues: {project: 'sample'}});
  const page = await find('Frontend loaded {literal}');
  verify(page.category === 'Sharpite.Frontend' && page.level === 'info' && page.fields.Window === 'main' &&
    page.fields.File === 'main.ts' && page.fields.Line === '42' && page.fields.project === 'sample', 'Invalid frontend metadata.');
  verify(!records.some(entry => entry.message === 'Filtered debug record'), 'The host filter allowed a debug entry.');
  off();
  await backend(false);
  await wait(100);
  verify(!records.some(entry => entry.message === 'Backend after detach'), 'A detached listener received a record.');
  await checkpoint('OK: .NET level filtering, structured frontend logging, host delivery and detach');
  await finish(null);
} catch (error) { off(); await finish(String(error)); }
</script></body></html>
'@

$buildOptions = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($NativeAdapterDirectory) {
    $native = (Resolve-Path -LiteralPath $NativeAdapterDirectory).Path
    $buildOptions += "-p:_SpNative=$native"
}
$project = "$probe/LoggingProbe.csproj"
$environment = @{}
if ($IsWindows -and !$Chromium) { $environment['WEBVIEW2_USER_DATA_FOLDER'] = Join-Path $probe 'browser-profile' }
$options = @(if ($Chromium) { '--chromium' })
if ($RuntimeIdentifier) {
    $build = Join-Path $probe 'build'
    $runner = Join-Path $build 'bin/Sharpite.Cli/release/Sharpite.Cli.dll'
    $generator = Join-Path $build 'bin/Sharpite.Generator/release/Sharpite.Generator.dll'
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output `
        --artifacts-path $build -m:1 -p:UseSharedCompilation=false -v:q "-p:_SpRunner=$runner" "-p:_SpGenerator=$generator" @buildOptions
    $options += "--expect-rid=$RuntimeIdentifier"
} else {
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q @buildOptions
    $output = "$probe/bin/Release/net11.0"
}
$suffix = if ($IsWindows) { '.exe' } else { '' }
Invoke-SharpiteSmoke "$output/LoggingProbe$suffix" $options -Environment $environment
