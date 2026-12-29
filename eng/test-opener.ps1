#Requires -Version 7.3
param([switch] $Chromium)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/opener-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/OpenerProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

var root = Path.Combine(AppContext.BaseDirectory, "opener fixture");
var folder = Path.Combine(root, "public");
var privateFolder = Path.Combine(folder, "private");
var sideFolder = Path.Combine(root, "public-sibling");
Directory.CreateDirectory(privateFolder);
Directory.CreateDirectory(sideFolder);
var report = Path.Combine(folder, "report #100%.txt");
var readme = Path.Combine(folder, "readme Å.txt");
var privateFile = Path.Combine(privateFolder, "restricted.txt");
var outside = Path.Combine(sideFolder, "outside.txt");
foreach (var file in new[] { report, readme, privateFile, outside }) File.WriteAllText(file, "Sharpite opener fixture.\n");

var link = "";
if (OperatingSystem.IsLinux())
{
    link = Path.Combine(folder, "linked.txt");
    if (!File.Exists(link)) File.CreateSymbolicLink(link, outside);
}
Probe.Paths = [folder, report, readme, privateFile, outside, link];
Probe.UseFileHandler = args.Contains("--file-handler");
Probe.ExpectUnavailable = args.Contains("--expect-unavailable");
Probe.AllowedUrl = Environment.GetEnvironmentVariable("SHARPITE_OPENER_EXPECTED_URL") ?? "";
var namedDesktop = OperatingSystem.IsLinux() ? Environment.GetEnvironmentVariable("SHARPITE_OPENER_NAMED_DESKTOP") : null;
Probe.UseNamedHandler = !string.IsNullOrEmpty(namedDesktop) && Probe.AllowedUrl.Length != 0;
var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.opener." + Guid.NewGuid().ToString("N"), "Opener probe")
    .CaptureFrontendErrors().MainWindow(w =>
    {
        w.Profile("opener").AllowOpenerPath(folder, OpenerAccess.Open)
            .AllowOpenerPath(report, OpenerAccess.Open)
            .AllowOpenerPath(folder, OpenerAccess.Reveal, includeDescendants: true)
            .DenyOpenerPath(privateFolder, OpenerAccess.Reveal, includeDescendants: true);
        if (Probe.AllowedUrl.Length != 0)
            w.AllowOpenerUrl("sharpite-opener-test://hand-off/allowed", includeDescendants: true)
                .DenyOpenerUrl("sharpite-opener-test://hand-off/allowed/private", includeDescendants: true);
        if (Probe.UseNamedHandler)
            w.AllowOpenerPath(outside, OpenerAccess.Open)
                .AllowOpenerPathWith("recorder", folder, includeDescendants: true)
                .DenyOpenerPathWith("recorder", privateFolder, includeDescendants: true)
                .AllowOpenerUrlWith("recorder", "sharpite-opener-test://hand-off/allowed", includeDescendants: true)
                .DenyOpenerUrlWith("recorder", "sharpite-opener-test://hand-off/allowed/private", includeDescendants: true);
    });
if (Probe.UseNamedHandler)
    builder.RegisterOpener("recorder", namedDesktop!).RegisterOpener("ungranted-recorder", namedDesktop!);
if (Probe.AllowedUrl.Length != 0) builder.Window("url-peer", w => w.Navigate("/?url-peer"));
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 25, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: desktop opener scopes and shell requests");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("the opener permission and shell checks");
app.Run();

/// <summary>Provides fixture paths and records the opener smoke outcome.</summary>
public static class Probe
{
    private static int completed;
    internal static string[] Paths = [];
    internal static string AllowedUrl = "";
    internal static bool UseFileHandler, ExpectUnavailable, UseNamedHandler;
    internal static SmokeTest Smoke = null!;
    /// <summary>Returns the generated fixture paths.</summary>
    [JsFunction] public static string[] Inputs() => Paths;
    /// <summary>Returns the expected opener, file manager and selected handler availability.</summary>
    [JsFunction] public static bool[] Mode() => [UseFileHandler, ExpectUnavailable, UseNamedHandler];
    /// <summary>Returns the URI expected by the isolated default handler.</summary>
    [JsFunction] public static string UrlInput() => AllowedUrl;
    /// <summary>Records a completed check.</summary>
    [JsFunction] public static void Checkpoint(string message) => Console.WriteLine(message);
    /// <summary>Completes the smoke test.</summary>
    [JsFunction] public static void Finish(bool peer, string? error)
    {
        if (error is not null) { Smoke.Fail(error); return; }
        int flag = peer ? 2 : 1;
        int expected = AllowedUrl.Length == 0 ? 1 : 3;
        if ((Interlocked.Or(ref completed, flag) | flag) == expected) Smoke.Pass();
    }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><body>Sharpite opener probe<script type="module">
import {desktop, inputs, mode, urlInput, checkpoint, finish} from './sharpite/bindings.js';
const {opener} = desktop;
const peer = location.search === '?url-peer';
async function forbidden(request) {
  try { await request; }
  catch (error) { if (error.message === 'forbidden') return; throw error; }
  throw new Error('A request outside the operation grant was accepted.');
}
try {
  const allowedUrl = await urlInput();
  const [folder, report, readme, privateFile, outside, link] = await inputs();
  const [fileHandler, unavailable, named] = await mode();
  if (peer) {
    await forbidden(opener.openUrl(allowedUrl));
    await checkpoint('OK: the ungranted peer cannot dispatch the allowed URI');
    if (named) {
      await forbidden(opener.openPathWith(report, 'recorder'));
      await forbidden(opener.openUrlWith(allowedUrl, 'recorder'));
      await checkpoint('OK: the ungranted peer cannot invoke the selected file or URI handler');
    }
  } else {
    await forbidden(opener.openPath(readme));
    await forbidden(opener.reveal(privateFile));
    await forbidden(opener.reveal(outside));
    await forbidden(opener.reveal([report, outside]));
    if (link) await forbidden(opener.reveal(link));
    const missing = await opener.reveal(report + '.missing');
    if (missing !== false) throw new Error('A missing item was submitted.');
    await checkpoint('OK: operation grants, exact paths, descendant excludes, missing files and a denied batch');
    if (!unavailable && !await opener.openPath(fileHandler ? report : folder)) throw new Error('The default handler refused an existing path.');
    const selected = await opener.reveal([report, readme, report]);
    if (selected === unavailable) throw new Error('Unexpected file manager response.');
    await checkpoint(unavailable ? 'OK: reveal reported unavailable without a file manager' : 'OK: default open and batch reveal accepted');
    if (allowedUrl) {
      await forbidden(opener.openUrl('sharpite-opener-test://hand-off/allowed/private/file'));
      await forbidden(opener.openUrl(allowedUrl.replace('sharpite-opener-test:', 'sharpite-opener-other:')));
      if (!await opener.openUrl(allowedUrl)) throw new Error('GIO refused the allowed URI.');
      await checkpoint('OK: URI descendant grant, deny override, and separate scheme exclusion');
    }
    if (named) {
      await forbidden(opener.openPathWith(report, 'ungranted-recorder'));
      await forbidden(opener.openUrlWith(allowedUrl, 'ungranted-recorder'));
      await forbidden(opener.openPathWith(privateFile, 'recorder'));
      await forbidden(opener.openPathWith(outside, 'recorder'));
      if (link) await forbidden(opener.openPathWith(link, 'recorder'));
      await forbidden(opener.openUrlWith('sharpite-opener-test://hand-off/allowed/private/file', 'recorder'));
      await forbidden(opener.openUrlWith(allowedUrl.replace('sharpite-opener-test:', 'sharpite-opener-other:'), 'recorder'));
      if (!await opener.openPathWith(report, 'recorder') || !await opener.openUrlWith(allowedUrl, 'recorder'))
        throw new Error('GIO refused the allowed file or URI for the selected handler.');
      await checkpoint('OK: named grants are exact to the handler and independent of default path grants');
    }
  }
  await finish(peer, null);
} catch (error) { await finish(peer, String(error)); }
</script></body></html>
'@

$buildOptions = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build "$probe/OpenerProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @buildOptions
$suffix = if ($IsWindows) { '.exe' } else { '' }
$executable = "$probe/bin/Release/net11.0/OpenerProbe$suffix"
$options = @(if ($Chromium) { '--chromium' })
if ($IsLinux) {
    Invoke-SharpiteSmoke sh (@("$PSScriptRoot/test-opener-linux.sh", $executable) + $options)
} else {
    Invoke-SharpiteSmoke $executable $options
}
