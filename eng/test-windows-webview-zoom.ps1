#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $CheckKeyboard,
    [switch] $CheckAccelerators,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Run this probe on Windows with WebView2.' }
if ($CheckAccelerators -and !$CheckKeyboard) { throw '-CheckAccelerators requires -CheckKeyboard.' }
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profile.' }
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

bool checkAccelerators = args.Length == 2 && args[1] == "--check-accelerators";
bool checkKeyboard = checkAccelerators || (args.Length == 2 && args[1] == "--check-keyboard");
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
        Console.WriteLine(checkAccelerators
            ? "PASS: WebView2 F5 reloaded only the ordinary window and reached the page when browser accelerator keys were disabled"
            : checkKeyboard ? "PASS: WebView2 zoom shortcut changes an ordinary peer only, and host zoom works with browser controls disabled"
            : "PASS: WebView2 loaded a same-profile peer with native zoom controls disabled and host zoom reached 137 percent");
        Environment.ExitCode = 0;
    }
    else if (error.StartsWith("SKIP: ", StringComparison.Ordinal))
    {
        Console.WriteLine(error);
        Environment.ExitCode = 77;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
using var quit = new CancellationTokenSource();
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("ordinary WebView2 page");
var verification = Probe.Run(app, ordinaryTitle, blockedTitle, checkKeyboard, checkAccelerators, smoke, quit.Token);
try { app.Run(); }
finally
{
    quit.Cancel();
    verification.GetAwaiter().GetResult();
}

/// <summary>Reports readiness and trusted keyboard input from the local test pages.</summary>
public static class Probe
{
    private const ushort Control = 0x11, NumpadPlus = 0x6B, Acknowledge = 0x51, Reload = 0x74;
    private static readonly TaskCompletionSource ordinaryReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource blockedReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource ordinaryInput = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource blockedInput = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource ordinaryReload = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource blockedReload = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource blockedReloadKey = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Records the page that installed its trusted keyboard listener.</summary>
    [JsFunction]
    public static void PageReady(bool blocked, bool reloaded)
    {
        if (reloaded) (blocked ? blockedReload : ordinaryReload).TrySetResult();
        else (blocked ? blockedReady : ordinaryReady).TrySetResult();
    }

    /// <summary>Records the follow-up key delivered to the active browser document.</summary>
    [JsFunction]
    public static void KeyObserved(bool blocked) => (blocked ? blockedInput : ordinaryInput).TrySetResult();

    /// <summary>Records a native reload shortcut forwarded to the configured browser document.</summary>
    [JsFunction]
    public static void ReloadKeyObserved(bool blocked)
    {
        if (blocked) blockedReloadKey.TrySetResult();
    }

    internal static async Task Run(SharpiteApp app, string ordinaryTitle, string blockedTitle, bool checkKeyboard,
        bool checkAccelerators, SmokeTest smoke, CancellationToken token)
    {
        try
        {
            await ordinaryReady.Task.WaitAsync(token);
            if (checkKeyboard)
                await CheckBrowserShortcut(app, app.MainWindow, ordinaryTitle, blocked: false, checkAccelerators, smoke, token);

            smoke.WaitingFor("blocked WebView2 page");
            Window blocked = await app.OpenWindowAsync("blocked", w =>
            {
                w.Profile("shared").Title(blockedTitle).Navigate("/?blocked");
                if (checkAccelerators) w.DisableWebView2BrowserAcceleratorKeys();
                else w.DisableWebView2ZoomControls();
            });
            await blockedReady.Task.WaitAsync(token);
            if (checkKeyboard)
                await CheckBrowserShortcut(app, blocked, blockedTitle, blocked: true, checkAccelerators, smoke, token);
            if (checkAccelerators)
            {
                smoke.Pass();
                return;
            }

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
        bool blocked, bool checkAccelerators, SmokeTest smoke, CancellationToken token)
    {
        smoke.WaitingFor($"trusted key delivery to the webview in {title}");
        Task acknowledgement = blocked ? blockedInput.Task : ordinaryInput.Task;
        if (!checkAccelerators)
        {
            window.SetZoom(100);
            for (int attempt = 0; attempt < 30 && (await window.GetStateAsync()).Zoom != 100; attempt++)
                await Task.Delay(50, token);
            if ((await window.GetStateAsync()).Zoom != 100)
                throw new InvalidOperationException("The view did not reach 100 percent zoom before testing the shortcut.");
        }
        window.Show();
        bool routed = false;
        for (int attempt = 0; attempt < 30 && !acknowledgement.IsCompleted; attempt++)
        {
            routed |= await SendFromUi(app, title, [Acknowledge], token, tryActivate: true);
            await Task.WhenAny(acknowledgement, Task.Delay(150, token));
            token.ThrowIfCancellationRequested();
        }
        if (!acknowledgement.IsCompleted)
            throw new InvalidOperationException(routed
                ? $"The focused WebView in {title} did not acknowledge a trusted keyboard event."
                : $"SKIP: The runner gave no webview child of {title} keyboard focus.");

        smoke.WaitingFor($"browser shortcut handling on {title}");
        ushort[] keys = checkAccelerators ? [Reload] : [Control, NumpadPlus];
        if (!await SendFromUi(app, title, keys, token))
            throw new InvalidOperationException("SKIP: The intended webview lost keyboard focus before the shortcut.");
        if (checkAccelerators)
        {
            if (blocked)
            {
                await blockedReloadKey.Task.WaitAsync(TimeSpan.FromSeconds(7), token);
                if (await Task.WhenAny(blockedReload.Task, Task.Delay(1200, token)) == blockedReload.Task)
                    throw new InvalidOperationException("F5 reloaded the page even with browser accelerator keys disabled.");
                token.ThrowIfCancellationRequested();
            }
            else await ordinaryReload.Task.WaitAsync(TimeSpan.FromSeconds(7), token);
            return;
        }
        for (int attempt = 0; attempt < 16; attempt++)
        {
            int zoom = (await window.GetStateAsync()).Zoom;
            if (blocked && zoom != 100) throw new InvalidOperationException($"Browser zoom changed to {zoom} percent in the blocked view.");
            if (!blocked && zoom > 100) return;
            await Task.Delay(50, token);
        }
        if (!blocked) throw new InvalidOperationException("The ordinary view received the input but its browser zoom did not increase.");
    }

    private static Task<bool> SendFromUi(SharpiteApp app, string title, ushort[] keys, CancellationToken token,
        bool tryActivate = false)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Dispatch(() =>
        {
            if (token.IsCancellationRequested)
            {
                result.TrySetCanceled(token);
                return;
            }
            try { result.TrySetResult(SendIfForeground(title, keys, tryActivate)); }
            catch (Exception exception) { result.TrySetException(exception); }
        });
        return result.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
    }

    private static bool SendIfForeground(string title, ushort[] keys, bool tryActivate)
    {
        nint target = FindWindow(null, title);
        if (target == 0 || GetWindowThreadProcessId(target, out uint process) != GetCurrentThreadId() ||
            process != Environment.ProcessId) return false;
        var name = new StringBuilder(160);
        GetWindowText(target, name, name.Capacity);
        if (name.ToString() != title) return false;
        if (tryActivate && GetForegroundWindow() != target)
            SetForegroundWindow(target); // Windows may refuse activation in a hosted session.
        if (GetForegroundWindow() != target) return false;
        var thread = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(0, ref thread) || !IsChild(target, thread.Focus)) return false;
        ushort[] guarded = [.. keys, Control, 0x10, 0x12, 0x5B, 0x5C];
        if (guarded.Any(key => (GetAsyncKeyState(key) & 0x8000) != 0))
            throw new InvalidOperationException("Synthetic input refused while a probe key or modifier is held.");
        if (GetForegroundWindow() != target || !GetGUIThreadInfo(0, ref thread) ||
            !IsChild(target, thread.Focus)) return false;
        Input[] input = keys.Select(key => Key(key)).Concat(keys.Reverse().Select(key => Key(key, up: true))).ToArray();
        int size = Marshal.SizeOf<Input>();
        uint accepted = SendInput((uint)input.Length, input, size);
        if (accepted == input.Length) return true;
        if (accepted > 0 && GetForegroundWindow() == target)
        {
            int held = Math.Min((int)accepted, input.Length - (int)accepted);
            Input[] releases = keys.Take(held).Reverse().Select(key => Key(key, up: true)).ToArray();
            if (releases.Length != 0) SendInput((uint)releases.Length, releases, size);
        }
        throw new InvalidOperationException($"Windows accepted {accepted} of {input.Length} probe keystrokes.");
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

    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int CaretLeft, CaretTop, CaretRight, CaretBottom;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string? className, string title);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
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
import { keyObserved, pageReady, reloadKeyObserved } from '/sharpite/bindings.js';
const blocked = location.search === '?blocked';
const focusButton = () => document.querySelector('button').focus();
focusButton();
addEventListener('focus', focusButton);
addEventListener('keydown', event => {
  if (!event.isTrusted) return;
  if (event.key.toLowerCase() === 'q' && !event.ctrlKey && !event.altKey && !event.metaKey) {
    event.preventDefault();
    void keyObserved(blocked);
  }
  if (event.key === 'F5') void reloadKeyObserved(blocked);
});
const reloaded = performance.getEntriesByType('navigation')[0]?.type === 'reload';
await pageReady(blocked, reloaded);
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
if ($CheckAccelerators) { $arguments += '--check-accelerators' }
elseif ($CheckKeyboard) { $arguments += '--check-keyboard' }
try {
    Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 80
} catch {
    if ($CheckKeyboard -and $_.Exception.Message.EndsWith(' exited with code 77.')) { exit 77 }
    throw
}
