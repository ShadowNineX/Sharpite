#Requires -Version 7.3
param(
    [Parameter(Mandatory)][ValidateSet('X11', 'Wayland')][string] $DisplayBackend,
    [switch] $BuildOnly,
    [ValidateSet('linux-x64', 'linux-arm64')][string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
if (!$BuildOnly -and (!$IsLinux -or $env:SHARPITE_TEST_PRIVATE_DISPLAY -cne '1')) {
    throw 'The GTK move fixture requires a private Linux display.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/linux-move-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'LinuxMoveProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>GTK move probe</title>'
Set-Content "$probe/Program.cs" ((@'
using System.Collections.Concurrent;
using System.Diagnostics;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("SHARPITE_TEST_PRIVATE_DISPLAY") != "1" ||
    args.Length != 1 || args[0] is not ("X11" or "Wayland"))
    throw new PlatformNotSupportedException("The move fixture requires a private Linux display.");

bool x11 = args[0] == "X11";
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.linuxmove.PROBE_ID", "GTK move probe")
    .UseBackend(WebViewBackend.System)
    .MainWindow(w => w.Title("Debounced PROBE_ID").Size(390, 280).DebounceLinuxX11Moves(Probe.Delay))
    .Window("peer", w => w.Title("Peer PROBE_ID").Size(390, 280))
    .Build();
Environment.ExitCode = 1;
using var stop = new CancellationTokenSource();
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine(x11
            ? "PASS: GTK3 X11 native move events delivered logical positions, debounce, independent peer and close cancellation"
            : "PASS: GTK3 native Wayland resized two windows and issued no global move events");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
var main = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
var peer = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
app.WindowReady += window => (window.Name == "main" ? main : peer).TrySetResult(window);
smoke.Begin("two GTK windows");
var verify = Probe.Run(app, main.Task, peer.Task, x11, smoke, stop.Token);
try { app.Run(); }
finally
{
    stop.Cancel();
    verify.GetAwaiter().GetResult();
}

internal static class Probe
{
    internal const int Delay = 1000;

    internal static async Task Run(SharpiteApp app, Task<Window> main, Task<Window> peerReady, bool x11,
        SmokeTest smoke, CancellationToken token)
    {
        try
        {
            await Task.WhenAll(main, peerReady).WaitAsync(token);
            Window debounced = await main;
            Window peer = await peerReady;
            var mainOrigin = await debounced.GetStateAsync();
            var peerOrigin = await peer.GetStateAsync();
            var mainMoves = new ConcurrentQueue<LinuxX11WindowPosition>();
            var peerMoves = new ConcurrentQueue<LinuxX11WindowPosition>();
            var mainMoved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var peerMoved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int wrongThread = 0;

            await OnUi(app, () =>
            {
                int ui = Environment.CurrentManagedThreadId;
                debounced.LinuxX11Moved += position =>
                {
                    if (Environment.CurrentManagedThreadId != ui) Interlocked.Increment(ref wrongThread);
                    mainMoves.Enqueue(position);
                    mainMoved.TrySetResult();
                };
                peer.LinuxX11Moved += position =>
                {
                    if (Environment.CurrentManagedThreadId != ui) Interlocked.Increment(ref wrongThread);
                    peerMoves.Enqueue(position);
                    peerMoved.TrySetResult();
                };
                debounced.Closed += () => closed.TrySetResult();
            }, token);

            if (!x11)
            {
                smoke.WaitingFor("live Wayland geometry without global move notifications");
                await OnUi(app, () =>
                {
                    debounced.SetPosition(151, 165);
                    peer.SetPosition(191, 205);
                }, token);
                await Resize(debounced, mainOrigin);
                await Resize(peer, peerOrigin);
                await Task.Delay(Delay + 150, token);
                if (!mainMoves.IsEmpty || !peerMoves.IsEmpty)
                    throw new InvalidOperationException("Native Wayland unexpectedly emitted a global move.");
                smoke.Pass();
                return;
            }

            var mainEnd = new LinuxX11WindowPosition(mainOrigin.X + 79, mainOrigin.Y + 44);
            var peerEnd = new LinuxX11WindowPosition(peerOrigin.X + 28, peerOrigin.Y + 30);
            smoke.WaitingFor("GTK applied each position in a debounced move burst");
            var burst = Stopwatch.StartNew();
            await Move(debounced, new(mainOrigin.X + 19, mainOrigin.Y + 22));
            await Move(debounced, new(mainOrigin.X + 47, mainOrigin.Y + 33));
            await Move(debounced, mainEnd);
            if (burst.ElapsedMilliseconds >= Delay || !mainMoves.IsEmpty)
                throw new InvalidOperationException("The configured positions did not arrive within the debounce interval.");
            await Move(peer, peerEnd);
            await peerMoved.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await mainMoved.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            CheckDelivery();

            smoke.WaitingFor("same-position and resize-only suppression");
            await OnUi(app, () => debounced.SetPosition(mainEnd.X, mainEnd.Y), token);
            await Resize(debounced, mainOrigin);
            await Task.Delay(Delay + 150, token);
            CheckDelivery();

            smoke.WaitingFor("closing a window with a pending GTK move");
            await Move(debounced, new(mainEnd.X + 15, mainEnd.Y + 20));
            await OnUi(app, debounced.Close, token);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await Task.Delay(Delay + 150, token);
            CheckDelivery();
            smoke.Pass();

            Task Move(Window window, LinuxX11WindowPosition point) => Observe(window,
                state => state.X == point.X && state.Y == point.Y,
                () => window.SetPosition(point.X, point.Y));

            Task Resize(Window window, WindowState origin) => Observe(window,
                state => state.Width == origin.Width + 40 && state.Height == origin.Height + 30,
                () => window.SetSize(origin.Width + 40, origin.Height + 30));

            async Task Observe(Window window, Func<WindowState, bool> expected, Action request)
            {
                var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Action<WindowState> check = state => { if (expected(state)) accepted.TrySetResult(); };
                await OnUi(app, () => { window.StateChanged += check; request(); }, token);
                try { await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5), token); }
                finally { window.StateChanged -= check; }
            }

            void CheckDelivery()
            {
                if (!mainMoves.ToArray().SequenceEqual([mainEnd]) ||
                    !peerMoves.ToArray().SequenceEqual([peerEnd]) || Volatile.Read(ref wrongThread) != 0)
                    throw new InvalidOperationException($"Unexpected GTK moves: main=[{string.Join(", ", mainMoves)}], peer=[{string.Join(", ", peerMoves)}].");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { smoke.Fail(exception.Message); }
    }

    private static Task OnUi(SharpiteApp app, Action action, CancellationToken token)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Dispatch(() =>
        {
            try { token.ThrowIfCancellationRequested(); action(); done.TrySetResult(); }
            catch (Exception exception) { done.TrySetException(exception); }
        });
        return done.Task.WaitAsync(token);
    }
}
'@).Replace('PROBE_ID', $id))

if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/LinuxMoveProbe"
if ($BuildOnly) {
    if ($IsWindows -and !$RuntimeIdentifier) { $exe += '.exe' }
    $exe
    return
}
$expected = if ($DisplayBackend -eq 'X11') { 'GdkX11Display' } else { 'GdkWaylandDisplay' }
$fixtureEnvironment = @{ GDK_BACKEND = $DisplayBackend.ToLowerInvariant() }
$lines = Invoke-SharpiteSmoke $exe @($DisplayBackend) -TraceChromium -TimeoutSeconds 75 -Environment $fixtureEnvironment
if ($lines -cnotcontains "Sharpite GTK display: $expected") {
    $lines | Write-Host
    throw "GTK did not select the expected $expected backend for the move fixture."
}
$lines | Where-Object { $_ -like 'PASS:*' } | Write-Host
