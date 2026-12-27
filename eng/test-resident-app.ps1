#Requires -Version 7.3
param([switch] $Chromium)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/resident-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/ResidentProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sharpite;

Environment.ExitCode = 1;
var builder = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.resident-probe." + Guid.NewGuid().ToString("N"), "Resident lifecycle probe")
    .KeepRunningWithoutWindows();
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
builder.Services.AddHostedService<LifetimeProbe>();
using (var app = builder.Build())
{
    Check.App = app;
    app.Run();
}
if (Environment.ExitCode != 17 || Check.Closed != 2 || LifetimeProbe.Started != 1 ||
    LifetimeProbe.Stopped != 1 || LifetimeProbe.Disposed != 1)
    throw new InvalidOperationException("The resident app shut down before completing both phases or did not dispose exactly once.");
Console.WriteLine("PASS: resident host kept services alive, reopened its closed main window and exited with 17 after disposal");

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
    internal static int Closed;
    private static Window? first;

    /// <summary>Closes the currently loaded window and schedules the next phase.</summary>
    [JsFunction]
    public static void DocumentReady() => App.Dispatch(() =>
    {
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
    });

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
                if (Closed == 1) App.OpenWindow("main", _ => { });
                else if (Closed == 2) App.Exit(17);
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
        App.Exit(1);
    }
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Resident lifecycle probe</title><script type="module" src="./check.js"></script>'
Set-Content "$probe/frontend/check.js" @'
import { documentReady } from './sharpite/bindings.js';
await documentReady();
'@

$backend = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
dotnet build $project -c Release -p:UseSharedCompilation=false -m:1 -v:q @backend
$suffix = if ($IsWindows) { '.exe' } else { '' }
$start = [Diagnostics.ProcessStartInfo]::new("$probe/bin/Release/net11.0/ResidentProbe$suffix")
$start.WorkingDirectory = $probe
$start.UseShellExecute = $false
if ($Chromium) { $start.ArgumentList.Add('--chromium') }
$child = [Diagnostics.Process]::Start($start)
try {
    if (!$child.WaitForExit(45000)) {
        $child.Kill($true)
        throw "The resident lifecycle probe timed out in $probe."
    }
    if ($child.ExitCode -ne 17) { throw "The resident lifecycle probe expected 17 and received $($child.ExitCode) in $probe." }
} finally { $child.Dispose() }
