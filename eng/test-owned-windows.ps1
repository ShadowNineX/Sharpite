#Requires -Version 7.3
param([switch] $Chromium)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/owner-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/OwnerProbe.csproj"
Set-Content "$probe/frontend/index.html" '<!doctype html><title>Owner probe</title>'
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.owner." + Guid.NewGuid().ToString("N"), "Owner probe")
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .MainWindow(w => w.Size(470, 340))
    .Window("panel", w => w.Size(340, 220).OwnedBy("main"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null) { Console.WriteLine("PASS: native window ownership, nested runtime companion, close cancellation and detachment"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail(error.Source + " " + error.Message);
var ready = new HashSet<string>();
var attempts = 0;
var closed = new HashSet<string>();
bool survived = false;
void Check()
{
    if (closed.Count != 2 || !survived) return;
    if (app.GetWindow("editor").Owner is not null || !closed.SetEquals(["main", "panel"]))
        smoke.Fail("A canceled companion did not survive independently.");
    else smoke.Pass();
}
app.WindowReady += window =>
{
    if (!ready.Add(window.Name)) return;
    Console.WriteLine("Owned windows ready: " + window.Name);
    if (ready.Count == 2)
    {
        if (app.GetWindow("panel").Owner != app.MainWindow) { smoke.Fail("Missing initial owner."); return; }
        smoke.PageLoaded("the nested editor webview after main and panel");
        app.OpenWindow("editor", w => w.Size(250, 190).OwnedBy("panel"));
    }
    else if (ready.Count == 1) smoke.PageLoaded("the other startup webview after " + window.Name);
    else if (ready.Count == 3)
    {
        smoke.Begin("owner close and cancellation");
        var main = app.MainWindow;
        var panel = app.GetWindow("panel");
        var editor = app.GetWindow("editor");
        if (main.Owner is not null || panel.Owner != main || editor.Owner != panel)
        {
            smoke.Fail("Missing nested owner.");
            return;
        }
        main.Closing += (_, e) =>
        {
            if (panel.Owner != main || editor.Owner != panel) smoke.Fail("Canceling a close lost children.");
            if (++attempts == 1) { e.Cancel = true; main.Close(); }
        };
        panel.Closing += (_, _) =>
        {
            if (attempts != 2 || panel.Owner is not null) smoke.Fail("Panel close did not respect owner cancellation.");
        };
        main.Closed += () => { closed.Add("main"); Check(); };
        panel.Closed += () => { closed.Add("panel"); Check(); };
        editor.Closing += (_, e) => { e.Cancel = true; survived = true; Check(); };
        editor.Closed += () => { if (!survived) smoke.Fail("A companion bypassed its close handler."); };
        main.Close();
    }
};
app.Run();
'@
$options = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build "$probe/OwnerProbe.csproj" -c Release -p:UseSharedCompilation=false -v:q @options
$exe = "$probe/bin/Release/net11.0/OwnerProbe$(if ($IsWindows) { '.exe' })"
$arguments = @(if ($Chromium) { '--chromium' })
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75
