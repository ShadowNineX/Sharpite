#Requires -Version 7.3
param([switch] $Chromium, [switch] $BuildOnly, [string] $RuntimeIdentifier)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/document-title-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'DocumentTitleProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

const string prefix = "Sharpite title · ";
const string mainCaption = "Native main caption";
const string peerCaption = "Native peer caption";
const string ridArgument = "--expect-rid=";
var expectedRid = args.FirstOrDefault(value => value.StartsWith(ridArgument, StringComparison.Ordinal))?[ridArgument.Length..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.documenttitle." + Guid.NewGuid().ToString("N"), "Document title probe")
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .MainWindow(window => window.Title(mainCaption))
    .Window("peer", window => window.Title(peerCaption).Navigate("/peer.html").DisablePageJavaScript())
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: top-level document titles, navigation, script changes, peer isolation and separate captions");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var titleNotifications = new HashSet<(string Window, string Title)>();
bool peerLoaded = false;
bool navigated = false;
void Advance()
{
    if (!navigated && peerLoaded && titleNotifications.Contains(("main", "start")) &&
        titleNotifications.Contains(("peer", "peer")))
    {
        navigated = true;
        smoke.WaitingFor("the updated title after navigating the main window");
        app.MainWindow.Navigate("/next.html");
    }
}
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window =>
{
    if (window.Name == "peer") peerLoaded = true;
    Advance();
};
app.DocumentTitleChanged += async (window, title) =>
{
    if (!title.StartsWith(prefix, StringComparison.Ordinal)) return;
    try
    {
        var observed = (window.Name, title[prefix.Length..]);
        if (observed is not (("main", "start") or ("main", "loaded") or ("main", "changed") or ("peer", "peer")))
            throw new InvalidOperationException($"Unexpected title '{title}' from '{window.Name}'.");
        titleNotifications.Add(observed);
        Advance();
        if (observed != ("main", "changed")) return;
        if (!navigated || (await window.GetStateAsync()).Title != mainCaption ||
            (await app.GetWindow("peer").GetStateAsync()).Title != peerCaption)
            throw new InvalidOperationException("The wrong document reported the change or a caption was modified.");
        smoke.Pass();
    }
    catch (Exception error) { smoke.Fail(error.Message); }
};
smoke.Begin("top-level titles of both windows");
app.Run();
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Sharpite title · start</title>'
Set-Content "$probe/frontend/peer.html" @'
<!doctype html><meta charset="utf-8"><title>Sharpite title · peer</title>
<iframe src="/frame.html" title="Fixture frame"></iframe>
<script>document.title = 'Sharpite title · unexpected script';</script>
'@
Set-Content "$probe/frontend/frame.html" '<!doctype html><meta charset="utf-8"><title>Sharpite title · frame</title>'
Set-Content "$probe/frontend/next.html" @'
<!doctype html><meta charset="utf-8"><title>Sharpite title · loaded</title>
<script>addEventListener('load', () => { document.title = 'Sharpite title · changed'; });</script>
'@
$properties = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q @properties
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q @properties
}
$suffix = if ($RuntimeIdentifier) { if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } } elseif ($IsWindows) { '.exe' }
$exe = "$output/DocumentTitleProbe$suffix"
if ($BuildOnly) { $exe; return }
$arguments = @(
    if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" }
    if ($Chromium) { '--chromium' }
)
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75
