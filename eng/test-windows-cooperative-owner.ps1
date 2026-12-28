#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'The cooperative owner fixture requires Windows.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/cooperative-owner-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/CooperativeOwnerProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Cooperative owner probe</title>'
Set-Content "$probe/Program.cs" @'
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
Probe.Run(args);

/// <summary>Exercises cooperative ownership using only disposable native windows.</summary>
[SupportedOSPlatform("windows")]
public static class Probe
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    internal static void Run(string[] args)
    {
        if (args is ["--fixture-owner"])
        {
            PumpOwner(CreateOwner, window => Console.WriteLine(window), Task.Run(Console.ReadLine));
            return;
        }
        const string ridPrefix = "--expect-rid=";
        var rid = args.FirstOrDefault(arg => arg.StartsWith(ridPrefix, StringComparison.Ordinal))?[ridPrefix.Length..];
        if (rid is not null && rid != RuntimeInformation.RuntimeIdentifier)
            throw new InvalidOperationException($"Expected {rid}, got {RuntimeInformation.RuntimeIdentifier}.");
        using var app = SharpiteApp.CreateBuilder(args)
            .Identity("org.sharpite.probe.cooperative." + Guid.NewGuid().ToString("N"), "Cooperative owner probe").Build();
        Environment.ExitCode = 1;
        using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
        {
            if (error is null)
            {
                Console.WriteLine("PASS: cross-thread and cross-process native ownership, wrong PID rejection and cooperative retirement");
                Environment.ExitCode = 0;
            }
            else Console.Error.WriteLine(error);
            app.Quit();
        });
        app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
        app.WindowReady += window =>
        {
            if (window.Name == "main" && smoke.Begin("cooperative owner checks"))
                _ = Task.Run(() => Verify(app, smoke));
        };
        app.Run();
    }

    private static async Task Verify(SharpiteApp app, SmokeTest smoke)
    {
        try
        {
            var ready = new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    PumpOwner(CreateOwner, handle => ready.SetResult(handle), stop.Task);
                    ended.SetResult();
                }
                catch (Exception error) { ready.TrySetException(error); ended.TrySetException(error); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            try
            {
                var hwnd = await ready.Task.WaitAsync(Deadline);
                await VerifyOwner(app, hwnd, Environment.ProcessId, true, async () =>
                {
                    stop.TrySetResult();
                    await ended.Task.WaitAsync(Deadline);
                });
            }
            finally { stop.TrySetResult(); await ended.Task.WaitAsync(Deadline); }

            var start = new ProcessStartInfo(Environment.ProcessPath!, "--fixture-owner")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true
            };
            using var helper = Process.Start(start) ?? throw new InvalidOperationException("The private owner helper did not start.");
            try
            {
                var hwnd = nint.Parse((await helper.StandardOutput.ReadLineAsync().WaitAsync(Deadline))!);
                await VerifyOwner(app, hwnd, helper.Id, false, async () =>
                {
                    await helper.StandardInput.WriteLineAsync("close");
                    await helper.WaitForExitAsync().WaitAsync(Deadline);
                    if (helper.ExitCode != 0) throw new InvalidOperationException($"Owner helper exited with {helper.ExitCode}.");
                });
            }
            finally
            {
                if (!helper.HasExited) { helper.Kill(); await helper.WaitForExitAsync().WaitAsync(Deadline); }
            }
            smoke.Pass();
        }
        catch (Exception error) { smoke.Fail(error.ToString()); }
    }

    private static async Task VerifyOwner(SharpiteApp app, nint owner, int pid, bool waitReady, Func<Task> destroyOwner)
    {
        var name = Guid.NewGuid().ToString("N");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = new CancellationTokenSource();
        int closingCount = 0, closedCount = 0;
        void Ready(Window window) { if (window.Name == name) ready.TrySetResult(); }
        await OnUi(app, () => app.WindowReady += Ready);
        try
        {
            await OnUi(app, () =>
            {
                bool wrongPidAccepted = true;
                try { app.OpenWindow("wrong-pid", w => w.OwnedByNativeWindow(owner, pid ^ 1, lifetime.Token)); }
                catch (InvalidOperationException) { wrongPidAccepted = false; }
                if (wrongPidAccepted || app.TryGetWindow("wrong-pid", out _))
                    throw new InvalidOperationException("The wrong owner PID was accepted.");
                var window = app.OpenWindow(name, w => w.Title(name).OwnedByNativeWindow(owner, pid, lifetime.Token));
                window.Closing += (_, e) => { closingCount++; e.Cancel = true; };
                window.Closed += () => { closedCount++; closed.TrySetResult(); };
                nint frame = FindWindowW("SharpiteWindow", name);
                if (frame == 0 || GetWindow(frame, 4) != owner || (GetWindowLongW(frame, -16) & 0x40000000) != 0 ||
                    window.Owner is not null)
                    throw new InvalidOperationException("The Sharpite frame is not an owned top-level window.");
                if (!waitReady) lifetime.Cancel();
            });
            if (waitReady)
            {
                await ready.Task.WaitAsync(Deadline);
                await destroyOwner();
                lifetime.Cancel();
            }
            await closed.Task.WaitAsync(Deadline);
            if (!waitReady) await destroyOwner();
            await OnUi(app, () =>
            {
                if (closingCount != 0 || closedCount != 1 || app.TryGetWindow(name, out _) || (!waitReady && ready.Task.IsCompleted))
                    throw new InvalidOperationException("Cooperative retirement did not close the frame exactly once without veto or late readiness.");
            });
        }
        finally { await OnUi(app, () => app.WindowReady -= Ready); }
    }

    private static Task OnUi(SharpiteApp app, Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Dispatch(() =>
        {
            try { action(); completion.SetResult(); }
            catch (Exception error) { completion.SetException(error); }
        });
        return completion.Task.WaitAsync(Deadline);
    }

    private static nint CreateOwner()
    {
        nint window = CreateWindowExW(0x08000000, "STATIC", "Sharpite fixture owner", 0x80000000,
            0, 0, 120, 80, 0, 0, 0, 0);
        if (window == 0) throw new InvalidOperationException("Could not create the hidden owner.");
        return window;
    }

    private static void PumpOwner(Func<nint> create, Action<nint> publish, Task stop)
    {
        nint window = create();
        try
        {
            publish(window);
            var timeout = Stopwatch.StartNew();
            while (!stop.IsCompleted)
            {
                while (PeekMessageW(out var message, 0, 0, 0, 1)) DispatchMessageW(ref message);
                if (timeout.Elapsed > TimeSpan.FromSeconds(55)) throw new TimeoutException("The fixture owner did not receive shutdown.");
                Thread.Sleep(10);
            }
        }
        finally
        {
            if (!DestroyWindow(window)) throw new InvalidOperationException("The fixture owner could not destroy its HWND.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Private;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int width, int height, nint owner, nint menu, nint instance, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowW(string cls, string name);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message message, nint window, uint min, uint max, uint flags);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
}
'@
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/CooperativeOwnerProbe.exe"
if ($BuildOnly) { $exe; return }
$arguments = @(if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" })
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75
