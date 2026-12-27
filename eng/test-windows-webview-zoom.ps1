#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $CheckKeyboard,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Run this probe on Windows with WebView2.' }
if ($CheckKeyboard -and !$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'The keyboard check requires a disposable GitHub-hosted Windows desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/webview-zoom-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'WebViewZoomProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Text;
using Sharpite;
using Sharpite.Samples;

bool checkKeyboard = args.Length == 2 && args[1] == "--check-keyboard";
if (checkKeyboard && (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted"))
    throw new PlatformNotSupportedException("The browser input probe requires a hosted Windows desktop.");
if (args.Length != (checkKeyboard ? 2 : 1) || args[0] != RuntimeInformation.RuntimeIdentifier)
    throw new InvalidOperationException("The probe and Windows runtime architectures must match.");

var id = Guid.NewGuid().ToString("N");
var ordinaryTitle = $"Sharpite zoom ordinary {id}";
var blockedTitle = $"Sharpite zoom blocked {id}";
using var app = SharpiteApp.CreateBuilder()
    .Identity($"org.sharpite.probe.zoom.{id}", "WebView2 zoom controls")
    .MainWindow(w => w.Profile("shared").Title(ordinaryTitle).Navigate("/?ordinary"))
    .CaptureFrontendErrors()
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine(checkKeyboard
            ? "PASS: WebView2 zoom shortcut changes an ordinary peer only, and host zoom works with browser controls disabled"
            : "PASS: WebView2 loaded a same-profile peer with native zoom controls disabled and host zoom reached 137 percent");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
using var quit = new CancellationTokenSource();
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("ordinary WebView2 page");
var verification = Probe.Run(app, ordinaryTitle, blockedTitle, checkKeyboard, smoke, quit.Token);
try { app.Run(); }
finally
{
    quit.Cancel();
    verification.GetAwaiter().GetResult();
}

/// <summary>Reports readiness and trusted keyboard input from the local test pages.</summary>
public static class Probe
{
    private const ushort Control = 0x11, NumpadPlus = 0x6B, Acknowledge = 0x77;
    private static readonly TaskCompletionSource ordinaryReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource blockedReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource ordinaryInput = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource blockedInput = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Records the page that installed its trusted keyboard listener.</summary>
    [JsFunction]
    public static void PageReady(bool blocked) => (blocked ? blockedReady : ordinaryReady).TrySetResult();

    /// <summary>Records the follow-up key delivered to the active browser document.</summary>
    [JsFunction]
    public static void KeyObserved(bool blocked) => (blocked ? blockedInput : ordinaryInput).TrySetResult();

    internal static async Task Run(SharpiteApp app, string ordinaryTitle, string blockedTitle, bool checkKeyboard, SmokeTest smoke,
        CancellationToken token)
    {
        try
        {
            await ordinaryReady.Task.WaitAsync(token);
            if (checkKeyboard)
                await CheckBrowserShortcut(app, app.MainWindow, ordinaryTitle, ordinaryInput.Task, blocked: false, smoke, token);

            smoke.WaitingFor("blocked WebView2 page");
            Window blocked = await app.OpenWindowAsync("blocked", w => w.Profile("shared").Title(blockedTitle)
                .Navigate("/?blocked").DisableWebView2ZoomControls());
            await blockedReady.Task.WaitAsync(token);
            if (checkKeyboard)
                await CheckBrowserShortcut(app, blocked, blockedTitle, blockedInput.Task, blocked: true, smoke, token);

            smoke.WaitingFor("host zoom on the blocked WebView2");
            blocked.SetZoom(137);
            for (int attempt = 0; attempt < 30; attempt++)
            {
                if ((await blocked.GetStateAsync()).Zoom == 137)
                {
                    smoke.Pass();
                    return;
                }
                await Task.Delay(50, token);
            }
            smoke.Fail("Host zoom did not reach 137 percent with browser controls disabled.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { smoke.Fail(exception.Message); }
    }

    private static async Task CheckBrowserShortcut(SharpiteApp app, Window window, string title,
        Task acknowledgement, bool blocked, SmokeTest smoke, CancellationToken token)
    {
        smoke.WaitingFor($"browser shortcut and input acknowledgement on {title}");
        window.SetZoom(100);
        window.Show();
        bool submitted = false;
        for (int attempt = 0; attempt < 40 && !submitted; attempt++)
        {
            if ((await window.GetStateAsync()).Zoom == 100)
                submitted = await SendFromUi(app, title, token);
            if (!submitted) await Task.Delay(50, token);
        }
        if (!submitted) throw new InvalidOperationException("Input was refused because the intended window was not the foreground probe.");
        await acknowledgement.WaitAsync(TimeSpan.FromSeconds(7), token);
        for (int attempt = 0; attempt < 16; attempt++)
        {
            int zoom = (await window.GetStateAsync()).Zoom;
            if (blocked && zoom != 100) throw new InvalidOperationException($"Browser zoom changed to {zoom} percent in the blocked view.");
            if (!blocked && zoom > 100) return;
            await Task.Delay(50, token);
        }
        if (!blocked) throw new InvalidOperationException("The ordinary view received the input but its browser zoom did not increase.");
    }

    private static Task<bool> SendFromUi(SharpiteApp app, string title, CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Dispatch(() =>
        {
            if (token.IsCancellationRequested)
            {
                result.TrySetCanceled(token);
                return;
            }
            try { result.TrySetResult(SendIfForeground(title)); }
            catch (Exception exception) { result.TrySetException(exception); }
        });
        return result.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
    }

    private static bool SendIfForeground(string title)
    {
        nint foreground = GetForegroundWindow();
        GetWindowThreadProcessId(foreground, out uint process);
        if (process != Environment.ProcessId) return false;
        var name = new StringBuilder(160);
        GetWindowText(foreground, name, name.Capacity);
        if (name.ToString() != title) return false;
        ushort[] guarded = [Control, NumpadPlus, Acknowledge, 0x10, 0x12, 0x5B, 0x5C];
        if (guarded.Any(key => (GetAsyncKeyState(key) & 0x8000) != 0))
            throw new InvalidOperationException("Synthetic input refused while a probe key or modifier is held.");
        if (GetForegroundWindow() != foreground) return false;
        Input[] keys = [Key(Control), Key(NumpadPlus), Key(NumpadPlus, up: true), Key(Control, up: true),
            Key(Acknowledge), Key(Acknowledge, up: true)];
        int size = Marshal.SizeOf<Input>();
        uint accepted = SendInput((uint)keys.Length, keys, size);
        if (accepted == keys.Length) return true;
        if (accepted > 0 && GetForegroundWindow() == foreground)
        {
            Input[] releases = accepted switch
            {
                1 or 3 => [Key(Control, up: true)],
                2 => [Key(NumpadPlus, up: true), Key(Control, up: true)],
                5 => [Key(Acknowledge, up: true)],
                _ => []
            };
            if (releases.Length != 0) SendInput((uint)releases.Length, releases, size);
        }
        throw new InvalidOperationException($"Windows accepted {accepted} of {keys.Length} probe keystrokes.");
    }

    private static Input Key(ushort key, bool up = false) =>
        new() { Type = 1, Details = new() { Keyboard = new() { Key = key, Flags = up ? 2U : 0U } } };

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputData Details; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public nuint ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder title, int maximum);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>WebView2 zoom qualification</title>
<button type="button" autofocus>Browser zoom input probe</button>
<script type="module">
import { keyObserved, pageReady } from '/sharpite/bindings.js';
const blocked = location.search === '?blocked';
document.querySelector('button').focus();
addEventListener('keydown', event => {
  if (!event.isTrusted || event.key !== 'F8') return;
  event.preventDefault();
  void keyObserved(blocked);
});
await pageReady(blocked);
</script>
'@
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
$exe = "$output/WebViewZoomProbe$(if ($IsWindows -or $RuntimeIdentifier) { '.exe' })"
if ($BuildOnly) { $exe; return }
$arguments = @($rid)
if ($CheckKeyboard) { $arguments += '--check-keyboard' }
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 80
