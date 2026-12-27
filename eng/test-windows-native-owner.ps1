#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
if (!$IsWindows) { throw 'This probe requires Windows.' }
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$probe = Join-Path $root "artifacts/native-owner-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'NativeOwnerProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Native owner probe</title>'
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

var architecture = args.FirstOrDefault(value => value.StartsWith("--architecture=", StringComparison.Ordinal));
if (architecture is not null &&
    !architecture["--architecture=".Length..].Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
    throw new PlatformNotSupportedException($"Expected {architecture}, got {RuntimeInformation.ProcessArchitecture}.");
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.nativeowner.PROBE_ID", "Native owner probe")
    .CaptureFrontendErrors().MainWindow(w => w.Title("Native owner main PROBE_ID"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null) { Console.WriteLine("PASS: native owner relation and forced cleanup, including an early-destroyed peer"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += Probe.Ready;
smoke.Begin("main window");
app.Run();

/// <summary>Exercises a borrowed native owner on the application's UI thread.</summary>
public static partial class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static nint parent;
    private static int closing, closed;
    private static bool pendingReady;
    private const string ChildTitle = "Native owner child PROBE_ID";

    internal static void Ready(Window window)
    {
        try
        {
            if (window.Name == "main")
            {
                parent = MakeParent();
                var child = App.OpenWindow("child", w => w.Title(ChildTitle).OwnedByNativeWindow(parent));
                child.Closing += (_, e) => { closing++; e.Cancel = true; };
                child.Closed += () => closed++;
                Smoke.WaitingFor("owned WebView2 page");
            }
            else if (window.Name == "child")
            {
                var child = FindWindow("SharpiteWindow", ChildTitle);
                if (child == 0 || GetWindow(child, 4) != parent ||
                    (GetWindowLong(child, -16) & 0x40000000) != 0 || window.Owner is not null)
                    throw new InvalidOperationException("The child was not a top-level window with the requested native owner.");
                if (!DestroyWindow(parent)) throw new InvalidOperationException("Could not destroy the disposable owner.");
                parent = 0;
                if (closing != 0 || closed != 1 || App.TryGetWindow("child", out _))
                    throw new InvalidOperationException("Native owner destruction did not force one clean child close.");
                parent = MakeParent();
                var pending = App.OpenWindow("pending", w => w.OwnedByNativeWindow(parent));
                pending.Closing += (_, _) => closing++;
                pending.Closed += () => closed++;
                if (pendingReady) throw new InvalidOperationException("The early-destroy scenario already reached ready.");
                if (!DestroyWindow(parent)) throw new InvalidOperationException("Could not destroy the second owner.");
                parent = 0;
                if (closing != 0 || closed != 2 || App.TryGetWindow("pending", out _))
                    throw new InvalidOperationException("Early native owner destruction did not retire the pending window.");
                Smoke.WaitingFor("late WebView2 callbacks");
                _ = VerifyLateCallbacks();
            }
            else if (window.Name == "pending") pendingReady = true;
        }
        catch (Exception ex) { Smoke.Fail(ex.Message); }
    }

    private static async Task VerifyLateCallbacks()
    {
        await Task.Delay(1500);
        App.Dispatch(() =>
        {
            if (pendingReady || closed != 2 || App.TryGetWindow("pending", out _))
                Smoke.Fail("A late callback revived or duplicated a destroyed window.");
            else Smoke.Pass();
        });
    }

    private static nint MakeParent()
    {
        var result = CreateWindowEx(0, "STATIC", "", 0x00CF0000, 0, 0, 200, 150, 0, 0, 0, 0);
        return result != 0 ? result : throw new InvalidOperationException("Could not create the disposable owner.");
    }

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint owner, nint menu, nint instance, nint parameter);
    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string className, string title);
    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowLong(nint window, int index);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);
}
'@).Replace('PROBE_ID', $id))
$arguments = @()
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -p:AllowUnsafeBlocks=true -v:q
    $arguments += "--architecture=$($RuntimeIdentifier.Substring(4))"
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -p:AllowUnsafeBlocks=true -v:q
}
$exe = "$output/NativeOwnerProbe.exe"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75
