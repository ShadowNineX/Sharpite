#Requires -Version 7.3
param(
    [switch] $WithLocalProfile,
    [string] $ArtifactsPath,
    [string] $NativeDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$WithLocalProfile -and ($env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'Run this probe on a hosted Windows desktop or pass -WithLocalProfile to test only its own windows.'
}

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$artifacts = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { Join-Path $root 'artifacts' }
$probe = Join-Path $artifacts "menu-visibility-$id"
$project = Join-Path $probe 'MenuVisibilityProbe.csproj'
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$projectXml = Get-Content -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root))
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Native menu visibility</title>'
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Sharpite;
using Sharpite.Samples;

const string Main = "Menu visibility PROBE_ID", Peer = "Menu peer PROBE_ID";
var invoked = Channel.CreateUnbounded<int>();
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.menuvisibility.PROBE_ID", "Window menu visibility probe")
    .UseBackend(WebViewBackend.System)
    .MainWindow(w => w.Title(Main).Menu(m => m.Item("Original", "F9", () => invoked.Writer.TryWrite(1))))
    .Window("peer", w => w.Title(Peer))
    .Build();
var ready = Channel.CreateUnbounded<Window>();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 35, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: native Windows menus hid, updated and restored, kept accelerators and cleaned up detached handles");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.WindowReady += window => ready.Writer.TryWrite(window);
smoke.Begin("two owned WebView2 windows");
_ = Verify();
app.Run();

async Task Verify()
{
    try
    {
        var first = await ready.Reader.ReadAsync(timeout.Token);
        var second = await ready.Reader.ReadAsync(timeout.Token);
        var main = first.Name == "main" ? first : second;
        var peer = main == first ? second : first;
        (nint hwnd, nint other) = await OnUi(() => (Probe.Frame(Main), Probe.Frame(Peer)));
        Check(await peer.GetMenuVisibleAsync() == false && !await peer.SetMenuVisibleAsync(false) &&
            !await peer.SetMenuVisibleAsync(true), "visibility changed a window without a configured menu");
        await peer.SetMenuAsync(m => m.Item("Peer", () => { }));
        var original = await OnUi(() => Probe.GetMenu(hwnd));
        var peerMenu = await OnUi(() => Probe.GetMenu(other));
        Check(original != 0 && peerMenu != 0 && await main.GetMenuVisibleAsync() == true,
            "initial window menus were not attached");
        await Shortcut(hwnd, 0x78, 1);

        Check(await main.SetMenuVisibleAsync(false) && await main.SetMenuVisibleAsync(false) &&
            await main.GetMenuVisibleAsync() == false, "hide must be repeatable");
        Check(await OnUi(() => Probe.GetMenu(hwnd) == 0 && Probe.IsMenu(original) && Probe.GetMenu(other) == peerMenu),
            "hide detached the wrong menu or destroyed it");
        await main.SetMenuAsync(m => m.Item("Replacement", "F10", () => invoked.Writer.TryWrite(2)).Id("replacement"));
        await main.UpdateMenuItemAsync("replacement", "Updated while hidden");
        Check(await OnUi(() => Probe.GetMenu(hwnd) == 0 && !Probe.IsMenu(original) && Probe.GetMenu(other) == peerMenu),
            "replacement attached a hidden menu, leaked the old menu or changed the peer");
        await Shortcut(hwnd, 0x79, 2);

        Check(await main.SetMenuVisibleAsync(true) && await main.SetMenuVisibleAsync(true) &&
            await main.GetMenuVisibleAsync() == true, "show must be repeatable");
        var replacement = await OnUi(() => Probe.GetMenu(hwnd));
        Check(replacement != 0 && await OnUi(() => Probe.Label(replacement) == "Updated while hidden"),
            "show did not restore the updated menu label");
        await Shortcut(hwnd, 0x79, 2);

        Check(await peer.SetMenuVisibleAsync(false), "could not detach the peer menu before close");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Closed += () => closed.TrySetResult();
        peer.Close();
        await closed.Task.WaitAsync(timeout.Token);
        Check(await OnUi(() => !Probe.IsMenu(peerMenu) && Probe.GetMenu(hwnd) == replacement) &&
            await peer.GetMenuVisibleAsync() == null, "closing the peer leaked a detached menu or changed the main menu");
        smoke.Pass();
    }
    catch (Exception exception) { smoke.Fail(exception.ToString()); }
}

async Task Shortcut(nint hwnd, uint key, int expected)
{
    Check(await OnUi(() => Probe.PostMessage(hwnd, 0x0100, key, 1)), "could not post a key to the owned fixture window");
    Check(await invoked.Reader.ReadAsync(timeout.Token) == expected, "native accelerator called the wrong menu action");
}

Task<T> OnUi<T>(Func<T> callback)
{
    var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    app.Dispatch(() =>
    {
        try { completion.TrySetResult(callback()); }
        catch (Exception exception) { completion.TrySetException(exception); }
    });
    return completion.Task.WaitAsync(timeout.Token);
}

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}

static class Probe
{
    internal static nint Frame(string title)
    {
        nint frame = FindWindowEx(0, 0, "SharpiteWindow", title);
        if (frame == 0 || GetWindowThreadProcessId(frame, out uint process) != GetCurrentThreadId() ||
            process != (uint)Environment.ProcessId)
            throw new InvalidOperationException("The window handle does not belong to this process and UI thread.");
        return frame;
    }

    internal static string Label(nint menu)
    {
        var label = new System.Text.StringBuilder(100);
        return GetMenuString(menu, 0, label, label.Capacity, 0x0400) > 0 ? label.ToString() : "";
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string cls, string title);
    [DllImport("user32.dll", EntryPoint = "GetMenuStringW", CharSet = CharSet.Unicode)]
    private static extern int GetMenuString(nint menu, uint id, System.Text.StringBuilder text, int size, uint flags);
    [DllImport("user32.dll")] internal static extern nint GetMenu(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool IsMenu(nint menu);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    internal static extern bool PostMessage(nint hwnd, uint msg, nuint wparam, nint lparam);
}
'@).Replace('PROBE_ID', $id))

$output = Join-Path $probe 'output'
dotnet build $project -c Release -o $output --artifacts-path "$probe/build" -m:1 -p:UseSharedCompilation=false -v:q
if ($NativeDirectory) {
    Copy-Item -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll') -Destination $output
}
$profile = Join-Path $probe 'profile'
New-Item -ItemType Directory -Path $profile | Out-Null
Invoke-SharpiteSmoke (Join-Path $output 'MenuVisibilityProbe.exe') -TimeoutSeconds 60 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = $profile }
