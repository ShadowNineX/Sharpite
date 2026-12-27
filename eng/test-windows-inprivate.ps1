#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$BuildOnly -and (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Only run on a disposable GitHub-hosted Windows desktop.'
}
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) {
    throw 'Clear WEBVIEW2_USER_DATA_FOLDER so the browser uses the configured Sharpite profiles.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/inprivate-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'InPrivateProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

var architecture = args.FirstOrDefault(value => value.StartsWith("--architecture=", StringComparison.Ordinal));
if (architecture is not null &&
    !architecture["--architecture=".Length..].Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
    throw new PlatformNotSupportedException($"Expected {architecture}, got {RuntimeInformation.ProcessArchitecture}.");

var restarting = args.Contains("--restart");
var initial = restarting ? "normal-restart" : "normal";
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.inprivate.PROBE_ID", "InPrivate browser storage probe")
    .UseWebView2SingleSignOn()
    .CaptureFrontendErrors()
    .MainWindow(w => w.Profile("shared").Navigate("/?" + initial))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine(restarting
            ? "PASS: normal storage survived restart and InPrivate storage was cleared"
            : "PASS: same-name normal and InPrivate profiles separated cookies and localStorage");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
Probe.ExpectedPhase = initial;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin(initial);
app.Run();

/// <summary>Checks observations from the first navigation of each probe window.</summary>
public static class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    internal static string ExpectedPhase = "";

    /// <summary>Verifies the cookie and local storage values seen by the page on entry.</summary>
    [JsFunction]
    public static void Observed(string phase, string storage, string cookie) => App.Dispatch(() =>
    {
        if (phase != ExpectedPhase)
        {
            Smoke.Fail($"Expected phase {ExpectedPhase}, received {phase}.");
            return;
        }
        bool expectsNormal = phase is "normal-peer" or "normal-restart";
        string expected = expectsNormal ? "normal" : "";
        if (storage != expected || cookie != expected)
        {
            Smoke.Fail($"Unexpected first-navigation data in {phase}: local storage '{storage}', cookie '{cookie}'.");
            return;
        }
        try
        {
            switch (phase)
            {
                case "normal":
                    OpenPrivate("private");
                    break;
                case "private":
                    WaitFor("normal-peer");
                    App.OpenWindow("peer", w => w.Profile("shared").Navigate("/?normal-peer")
                        .UseWebView2InPrivateMode().UseWebView2InPrivateMode(false));
                    break;
                case "normal-restart":
                    OpenPrivate("private-restart");
                    break;
                case "normal-peer":
                case "private-restart":
                    Smoke.Pass();
                    break;
                default:
                    Smoke.Fail($"Unknown phase {phase}.");
                    break;
            }
        }
        catch (Exception exception) { Smoke.Fail(exception.Message); }
    });

    private static void OpenPrivate(string phase)
    {
        WaitFor(phase);
        WindowOptions? escaped = null;
        App.OpenWindow("private", options =>
        {
            escaped = options;
            options.Profile("shared").Navigate("/?" + phase).UseWebView2InPrivateMode();
        });
        // A retained builder reference must not turn a created private window into a normal one.
        escaped!.UseWebView2InPrivateMode(false);
    }

    private static void WaitFor(string phase)
    {
        ExpectedPhase = phase;
        Smoke.WaitingFor(phase);
    }
}
'@).Replace('PROBE_ID', $id))
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>InPrivate browser storage probe</title>
<script type="module">
import { observed } from '/sharpite/bindings.js';
const phase = location.search.slice(1);
const key = 'sharpite-inprivate-probe';
function readCookie() {
  const prefix = key + '=';
  return document.cookie.split('; ').find(part => part.startsWith(prefix))?.slice(prefix.length) ?? '';
}
const storage = localStorage.getItem(key) ?? '';
const cookie = readCookie();
if (phase === 'normal' || phase === 'private') {
  localStorage.setItem(key, phase);
  document.cookie = key + '=' + phase + '; Max-Age=86400; Path=/; Secure; SameSite=Lax';
  if (localStorage.getItem(key) !== phase || readCookie() !== phase)
    throw new Error('Both storage mechanisms must accept the ' + phase + ' marker.');
}
await observed(phase, storage, cookie);
</script>
'@

$arguments = @()
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
    $arguments += "--architecture=$($RuntimeIdentifier.Substring(4))"
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/InPrivateProbe$(if ($IsWindows -or $RuntimeIdentifier) { '.exe' })"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 80
Invoke-SharpiteSmoke $exe ($arguments + '--restart') -TimeoutSeconds 80
