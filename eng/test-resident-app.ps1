#Requires -Version 7.3
param([switch] $Chromium, [ValidateSet('win-x86')] [string] $RuntimeIdentifier)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($RuntimeIdentifier -and (!$IsWindows -or $Chromium)) { throw 'The win-x86 fixture requires Windows WebView2.' }
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/resident-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/ResidentProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sharpite;
using System.Runtime.InteropServices;

if (Environment.GetEnvironmentVariable("SHARPITE_EXPECT_X86") == "1" &&
    RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException("The resident lifecycle fixture must run in an x86 process.");

Environment.ExitCode = 1;
var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.resident-probe." + Guid.NewGuid().ToString("N"), "Resident lifecycle probe")
    .KeepRunningWithoutWindows()
    .ShouldQuit(Check.PermitQuit)
    .OnShutdown(() => Check.Shutdowns += LifetimeProbe.Stopped == 0 ? 1 : 100)
    .PostShutdown(() => Check.PostShutdowns += LifetimeProbe.Disposed == 1 ? 1 : 100);
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
builder.Services.AddHostedService<LifetimeProbe>();
using (var app = builder.Build())
{
    Check.App = app;
    app.Run();
}
if (Environment.ExitCode != 17 || Check.Closed != 2 || Check.VetoCalls != 2 ||
    Check.Shutdowns != 1 || Check.PostShutdowns != 1 || LifetimeProbe.Started != 1 ||
    LifetimeProbe.Stopped != 1 || LifetimeProbe.Disposed != 1)
    throw new InvalidOperationException("The resident app shut down before completing both phases or did not dispose exactly once.");
Console.WriteLine("PASS: resident host kept services alive, reopened its closed main window and exited with 17 after disposal");
Console.WriteLine("PASS: quit veto preserved the live browser, retry set the exit code, and shutdown callbacks ran once in order");

sealed class LifetimeProbe : IHostedService, IDisposable
{
    internal static int Started, Stopped, Disposed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Started);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Stopped);
        return Task.CompletedTask;
    }

    public void Dispose() => Interlocked.Increment(ref Disposed);
}

/// <summary>Confirms both documents can call the host before closing their windows.</summary>
public static class Check
{
    internal static SharpiteApp App = null!;
    internal static int Closed, VetoCalls, Shutdowns, PostShutdowns;
    internal static bool Failed;
    private static readonly TaskCompletionSource vetoObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Window? first;

    internal static bool PermitQuit()
    {
        if (++VetoCalls > 1 || Failed) return true;
        vetoObserved.TrySetResult();
        return false;
    }

    /// <summary>Closes the currently loaded window and schedules the next phase.</summary>
    [JsFunction]
    public static bool DocumentReady()
    {
        bool final = Closed == 2;
        App.Dispatch(CheckReady);
        return final;
    }

    private static void CheckReady()
    {
        if (Closed == 2)
        {
            App.Exit(9);
            return;
        }
        var window = App.MainWindow;
        if (Closed is < 0 or > 1 || (Closed == 1 && ReferenceEquals(first, window)))
        {
            Fail("The expected new main window was not created.");
            return;
        }
        first ??= window;
        window.Closed += () =>
        {
            ++Closed;
            if (App.Windows.Count != 0 || !ServiceIsRunning())
            {
                Fail("The native window was still open or the hosted service was stopped.");
                return;
            }
            _ = ContinueAfterClose();
        };
        window.Close();
    }

    /// <summary>Confirms the browser still answers after a veto and then requests accepted exit.</summary>
    [JsFunction]
    public static async Task FinishQuit()
    {
        await vetoObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), App.Stopping);
        App.Dispatch(() =>
        {
            if (Closed != 2 || VetoCalls != 1 || Shutdowns != 0 || !ServiceIsRunning())
            {
                Fail("The browser or host stopped after the veto.");
                return;
            }
            App.Exit(17);
        });
    }

    private static bool ServiceIsRunning() => LifetimeProbe.Started == 1 &&
        LifetimeProbe.Stopped == 0 && LifetimeProbe.Disposed == 0;

    private static async Task ContinueAfterClose()
    {
        // Leave the native close callback and leave the host idle before dispatching more work.
        await Task.Delay(150).ConfigureAwait(false);
        App.Dispatch(() =>
        {
            try
            {
                if (App.TryGetWindow("main", out _) || !ServiceIsRunning())
                    throw new InvalidOperationException("The window or hosted service was in the wrong state after close.");
                if (Closed is 1 or 2) App.OpenWindow("main", _ => { });
                else throw new InvalidOperationException("Unexpected closed window count.");
            }
            catch (Exception error)
            {
                Fail(error.Message);
            }
        });
    }

    private static void Fail(string message)
    {
        Console.Error.WriteLine(message);
        Failed = true;
        App.Exit(1);
    }
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Resident lifecycle probe</title><script type="module" src="./check.js"></script>'
Set-Content "$probe/frontend/check.js" @'
import { documentReady, finishQuit } from './sharpite/bindings.js';
if (await documentReady()) await finishQuit();
'@

$backend = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -p:UseSharedCompilation=false -m:1 -v:q
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -p:UseSharedCompilation=false -m:1 -v:q @backend
}
$suffix = if ($IsWindows) { '.exe' } else { '' }
$start = [Diagnostics.ProcessStartInfo]::new("$output/ResidentProbe$suffix")
$start.WorkingDirectory = $probe
$start.UseShellExecute = $false
if ($Chromium) { $start.ArgumentList.Add('--chromium') }
if ($RuntimeIdentifier) { $start.Environment['SHARPITE_EXPECT_X86'] = '1' }
$child = [Diagnostics.Process]::Start($start)
try {
    if (!$child.WaitForExit(45000)) {
        $child.Kill($true)
        throw "The resident lifecycle probe timed out in $probe."
    }
    if ($child.ExitCode -ne 17) { throw "The resident lifecycle probe expected 17 and received $($child.ExitCode) in $probe." }
    if ($RuntimeIdentifier) { Write-Host "PASS: resident lifecycle fixture ran as $RuntimeIdentifier" }
} finally { $child.Dispose() }
