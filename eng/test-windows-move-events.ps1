#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
if (!$IsWindows) { throw 'This move fixture requires Windows.' }
if (!$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'The programmatic move fixture requires a disposable GitHub-hosted desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/windows-move-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'WindowsMoveProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Windows move probe</title>'
Set-Content "$probe/Program.cs" ((@'
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
    throw new PlatformNotSupportedException("The move fixture requires a disposable hosted Windows desktop.");
if (args.Length != 1 || args[0] != RuntimeInformation.RuntimeIdentifier)
    throw new PlatformNotSupportedException($"Expected {args.FirstOrDefault()} but got {RuntimeInformation.RuntimeIdentifier}.");

using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.windowsmove.PROBE_ID", "Windows move probe")
    .MainWindow(w => w.Title("Debounced PROBE_ID").Size(420, 300).DebounceWindowsMoves(Probe.Delay))
    .Build();
Environment.ExitCode = 1;
using var stop = new CancellationTokenSource();
using var smoke = new SmokeTest(TimeProvider.System, 40, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: native Windows move events report the final physical position, preserve immediate state and peer delivery, and retire on close");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
var main = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
var peer = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
app.WindowReady += window => (window.Name == "main" ? main : peer).TrySetResult(window);
smoke.Begin("first native window");
var verify = Probe.Run(app, main.Task, peer.Task, smoke, stop.Token);
try { app.Run(); }
finally
{
    stop.Cancel();
    verify.GetAwaiter().GetResult();
}

internal static class Probe
{
    internal const int Delay = 650;

    internal static async Task Run(SharpiteApp app, Task<Window> main, Task<Window> peerReady, SmokeTest smoke,
        CancellationToken token)
    {
        try
        {
            Window debounced = await main.WaitAsync(token);
            smoke.WaitingFor("second native window");
            await app.OpenWindowAsync("peer", w => w.Title("Immediate PROBE_ID").Size(420, 300));
            Window peer = await peerReady.WaitAsync(token);
            var mainOrigin = await debounced.GetStateAsync();
            var peerOrigin = await peer.GetStateAsync();
            var mainEnd = new WindowsWindowPosition(mainOrigin.X + 73, mainOrigin.Y + 40);
            var peerFirst = new WindowsWindowPosition(peerOrigin.X + 11, peerOrigin.Y + 12);
            var peerEnd = new WindowsWindowPosition(peerOrigin.X + 22, peerOrigin.Y + 24);
            var mainMoves = new ConcurrentQueue<WindowsWindowPosition>();
            var peerMoves = new ConcurrentQueue<WindowsWindowPosition>();
            var mainMoved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var peerMoved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stateBeforeMove = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int wrongThread = 0;

            smoke.WaitingFor("physical move burst and immediate peer");
            await OnUi(app, () =>
            {
                int ui = Environment.CurrentManagedThreadId;
                debounced.WindowsMoved += position =>
                {
                    if (Environment.CurrentManagedThreadId != ui) Interlocked.Increment(ref wrongThread);
                    mainMoves.Enqueue(position);
                    mainMoved.TrySetResult();
                };
                peer.WindowsMoved += position =>
                {
                    if (Environment.CurrentManagedThreadId != ui) Interlocked.Increment(ref wrongThread);
                    peerMoves.Enqueue(position);
                    if (position == peerEnd) peerMoved.TrySetResult();
                };
                debounced.StateChanged += state =>
                {
                    if (state.X == mainEnd.X && state.Y == mainEnd.Y && mainMoves.IsEmpty)
                        stateBeforeMove.TrySetResult();
                };
                debounced.Closed += () => closed.TrySetResult();
                debounced.SetPosition(mainOrigin.X + 25, mainOrigin.Y + 20);
                debounced.SetPosition(mainOrigin.X + 45, mainOrigin.Y + 30);
                debounced.SetPosition(mainEnd.X, mainEnd.Y);
                peer.SetPosition(peerFirst.X, peerFirst.Y);
                peer.SetPosition(peerEnd.X, peerEnd.Y);
            }, token);
            await Task.WhenAll(mainMoved.Task, peerMoved.Task, stateBeforeMove.Task).WaitAsync(TimeSpan.FromSeconds(8), token);
            CheckDelivery();

            smoke.WaitingFor("resize-only and same-position suppression");
            await OnUi(app, () =>
            {
                debounced.SetPosition(mainEnd.X, mainEnd.Y);
                debounced.SetSize(mainOrigin.Width + 40, mainOrigin.Height + 30);
            }, token);
            var resized = await debounced.GetStateAsync();
            if (resized.X != mainEnd.X || resized.Y != mainEnd.Y || resized.Width == mainOrigin.Width)
                throw new InvalidOperationException("The resize-only operation did not retain the moved position.");
            await Task.Delay(TimeSpan.FromMilliseconds(Delay * 2), token);
            CheckDelivery();

            smoke.WaitingFor("native close with a pending move");
            await OnUi(app, () =>
            {
                debounced.SetPosition(mainEnd.X + 20, mainEnd.Y + 15);
                debounced.Close();
            }, token);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(8), token);
            await Task.Delay(TimeSpan.FromMilliseconds(Delay * 2), token);
            CheckDelivery();
            smoke.Pass();

            void CheckDelivery()
            {
                if (!mainMoves.ToArray().SequenceEqual([mainEnd]) ||
                    !peerMoves.ToArray().SequenceEqual([peerFirst, peerEnd]) || Volatile.Read(ref wrongThread) != 0)
                    throw new InvalidOperationException($"Unexpected native moves: main=[{string.Join(", ", mainMoves)}], peer=[{string.Join(", ", peerMoves)}].");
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

$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
    [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $rid --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/WindowsMoveProbe.exe"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe @($rid) -TimeoutSeconds 70
