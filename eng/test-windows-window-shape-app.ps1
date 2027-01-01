#Requires -Version 7.3
param([switch] $WithLocalProfile, [string] $NativeDirectory, [string] $ArtifactsPath = $env:CODEX_BUILD_OUT)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'The window shape fixture requires Windows and WebView2.' }
if (!$WithLocalProfile -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Pass -WithLocalProfile to test only the fixture windows on this desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if (!$NativeDirectory) { $NativeDirectory = Join-Path $root "artifacts/native/$rid" }
$native = (Resolve-Path -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll')).Path
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root 'artifacts' }

$probe = Join-Path $ArtifactsPath "window-shape-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/profile" | Out-Null
$project = "$probe/WindowShapeProbe.csproj"
$projectXml = Get-Content -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root))
Set-Content -LiteralPath "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Native shape probe</title>'
Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

string id = Guid.NewGuid().ToString("N");
string title = "Shape fixture " + id;
using var app = SharpiteApp.CreateBuilder().Identity("org.sharpite.probe.shape." + id, "Shape probe")
    .UseBackend(WebViewBackend.System)
    .MainWindow(w => w.Title(title).Size(400, 300).Borderless(true))
    .Window("peer", w => w.Title(title + " peer").Size(400, 300).Borderless(true))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: live Sharpite WebView2 window applied, resized and cleared a native shape while an owned peer remained rectangular");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var main = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
var peer = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
app.WindowReady += window => (window.Name == "main" ? main : peer).TrySetResult(window);
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("two WebView2 windows");
_ = Verify();
app.Run();

async Task Verify()
{
    try
    {
        await Task.WhenAll(main.Task, peer.Task);
        Window window = await main.Task;
        nint frame = Probe.FindOwned(title), other = Probe.FindOwned(title + " peer");
        try
        {
            _ = window.SetWindowsShapeAsync([new DesktopRect(0, 0, int.MaxValue, 1)]);
            throw new InvalidOperationException("The GDI coordinate limit was not enforced.");
        }
        catch (ArgumentException) { }
        await NeedShape([new(0, 0, 180, 70), new(0, 70, 70, 150)]);
        await OnUi(() => Probe.Check(frame, other, 3));
        var before = await window.GetStateAsync();
        window.SetSize(245, 220);
        var after = await window.GetStateAsync();
        if (after.Width == before.Width || after.Height == before.Height)
            throw new InvalidOperationException("The fixture window did not resize.");
        await OnUi(() => Probe.Check(frame, other, 3));
        await NeedShape([new(0, 0, 180, 160)]);
        await OnUi(() => Probe.Check(frame, other, 2));
        await NeedShape([]);
        await OnUi(() => Probe.Check(frame, other, 0));
        smoke.Pass();

        async Task NeedShape(IReadOnlyList<DesktopRect> rectangles)
        {
            if (!await window.SetWindowsShapeAsync(rectangles))
                throw new InvalidOperationException($"Shape API failed for {rectangles.Count} rectangles.");
        }
    }
    catch (Exception exception) { smoke.Fail(exception.Message); }
}
Task OnUi(Action action)
{
    var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    app.Dispatch(() =>
    {
        try { action(); completed.SetResult(); }
        catch (Exception exception) { completed.SetException(exception); }
    });
    return completed.Task;
}

internal static class Probe
{
    internal static nint FindOwned(string title)
    {
        nint handle = FindWindow("SharpiteWindow", title);
        if (handle == 0 || GetWindowThreadProcessId(handle, out uint pid) == 0 || pid != (uint)Environment.ProcessId)
            throw new InvalidOperationException("Expected an owned Sharpite HWND.");
        return handle;
    }

    internal static void Check(nint target, nint peer, int expected)
    {
        nint region = CreateRectRgn(0, 0, 0, 0);
        if (region == 0) throw new InvalidOperationException("Could not allocate a region.");
        try
        {
            int result = GetWindowRgn(target, region);
            if (result != expected)
                throw new InvalidOperationException($"Expected target region {expected} and rectangular peer, got {result}.");
            if (expected > 0 && (!PtInRegion(region, 125, 35) || !PtInRegion(region, 25, 105) ||
                PtInRegion(region, 125, 105) != (expected == 2)))
                throw new InvalidOperationException($"Native region {expected} points differed: {PtInRegion(region, 125, 35)} / {PtInRegion(region, 25, 105)} / {PtInRegion(region, 125, 105)}.");
            if (GetWindowRgn(peer, region) != 0) throw new InvalidOperationException("The peer unexpectedly acquired a window region.");
        }
        finally { DeleteObject(region); }
    }

    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)] static extern nint FindWindow(string type, string title);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] static extern int GetWindowRgn(nint window, nint region);
    [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] static extern bool PtInRegion(nint region, int x, int y);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint handle);
}
'@
$output = "$probe/output"
dotnet build $project -c Release -o $output --artifacts-path "$probe/build" -p:UseSharedCompilation=false --disable-build-servers -v:q
Copy-Item -LiteralPath $native -Destination $output
Invoke-SharpiteSmoke "$output/WindowShapeProbe.exe" @() -TimeoutSeconds 40 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = "$probe/profile" }
