#Requires -Version 7.3
param([switch] $BuildOnly, [string] $RuntimeIdentifier)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/user-agent-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/UserAgentProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Net;
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

const string ridArgument = "--expect-rid=";
var expectedRid = args.FirstOrDefault(value => value.StartsWith(ridArgument, StringComparison.Ordinal))?[ridArgument.Length..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.useragent." + Guid.NewGuid().ToString("N"), "User agent probe")
    .UseBackend(WebViewBackend.System)
    .MainWindow(w => w.Profile("shared").Navigate("/?peer-first"))
    .UseAssetMiddleware(next => (window, request, token) =>
    {
        if (request.RequestUri!.AbsolutePath != "/agent.txt") return next(window, request, token);
        var agent = request.Headers.TryGetValues("User-Agent", out var values) ? string.Join(" ", values) : "";
        var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(agent) };
        reply.Headers.CacheControl = new() { NoStore = true };
        return ValueTask.FromResult(reply);
    })
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: user agent override persisted across navigation and preserved the default peer");
        if (Probe.HeaderCount == 4)
            Console.WriteLine("PASS: asset middleware observed the expected User-Agent on all four requests");
        else
            Console.WriteLine($"Asset middleware exposed User-Agent on {Probe.HeaderCount} of 4 local fetches.");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.Run();

/// <summary>Qualifies per-window browser user agents with the same configured profile name.</summary>
public static class Probe
{
    private const string CustomAgent = "SharpiteUserAgentProbe/1.0";
    private static string? defaultAgent, defaultHeader;
    private static bool customFirst, peerSecond, customSecond;
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    internal static int HeaderCount;

    /// <summary>Checks the current JavaScript and optional asset request user agent.</summary>
    [JsFunction] public static void Check(string page, string agent, string header) => App.Dispatch(() =>
    {
        Smoke.Begin("the default and custom user agents");
        if (header.Length > 0) HeaderCount++;
        switch (page)
        {
            case "peer-first" when defaultAgent is null && agent.Length > 0 && agent != CustomAgent:
                defaultAgent = agent;
                defaultHeader = header.Length == 0 ? null : header;
                Smoke.WaitingFor("the custom window's first document");
                App.OpenWindow("custom", window => window.Profile("shared").Navigate("/?custom-first")
                    .UseWebViewUserAgent(CustomAgent));
                break;
            case "custom-first" when defaultAgent is not null && !customFirst &&
                agent == CustomAgent && (header.Length == 0 || header == CustomAgent):
                customFirst = true;
                Smoke.WaitingFor("both user agents after host navigation");
                App.MainWindow.Navigate("/?peer-second");
                App.GetWindow("custom").Navigate("/?custom-second");
                break;
            case "peer-second" when customFirst && !peerSecond && agent == defaultAgent &&
                (header.Length == 0 || header == (defaultHeader ?? defaultAgent)):
                peerSecond = true;
                break;
            case "custom-second" when customFirst && !customSecond && agent == CustomAgent &&
                (header.Length == 0 || header == CustomAgent):
                customSecond = true;
                break;
            default:
                Smoke.Fail($"Unexpected JavaScript or request user agent in {page}.");
                return;
        }
        if (peerSecond && customSecond) Smoke.Pass();
    });

    /// <summary>Reports a browser fetch or generated binding failure.</summary>
    [JsFunction] public static void Fail(string message) => Smoke.Fail(message);
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>User agent probe</title>
<script type="module">
import {check, fail} from './sharpite/bindings.js';
const page = location.search.slice(1);
try {
  const response = await fetch('/agent.txt?' + page, {cache:'no-store'});
  if (!response.ok) throw new Error('asset probe returned ' + response.status);
  await check(page, navigator.userAgent, await response.text());
} catch (error) {
  await fail(page + ': ' + (error?.message || error));
}
</script>
'@
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish "$probe/UserAgentProbe.csproj" -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build "$probe/UserAgentProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$suffix = if ($RuntimeIdentifier) { if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } } elseif ($IsWindows) { '.exe' }
$exe = "$output/UserAgentProbe$suffix"
if ($BuildOnly) { $exe; return }
$arguments = @(if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" })
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 90
