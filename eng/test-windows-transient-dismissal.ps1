#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $WithHostedInput,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier,
    [string] $ArtifactsPath,
    [string] $NativeDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or ($BuildOnly -eq $WithHostedInput)) {
    throw 'On Windows, choose -BuildOnly or -WithHostedInput.'
}
if ($WithHostedInput -and ($env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch')) {
    throw 'Live transient dismissal input requires a disposable GitHub-hosted Windows desktop.'
}

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probeRoot = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { Join-Path $root 'artifacts' }
$probe = Join-Path $probeRoot "transient-dismissal-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'TransientDismissalProbe.csproj'
$demoProject = Get-Content -Raw -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj"
$demoProject.Replace('../../', "$([Security.SecurityElement]::Escape($root))/") | Set-Content -LiteralPath $project

Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Text;
using Sharpite;
using Sharpite.Samples;

if (args.Length != 2 || args[0] != "--hosted-input" || args[1] != RuntimeInformation.RuntimeIdentifier ||
    !OperatingSystem.IsWindows() || !Probe.IsHosted)
    throw new PlatformNotSupportedException("The live probe requires an architecture-matched disposable hosted Windows desktop.");

using var app = SharpiteApp.CreateBuilder()
    .Identity($"org.sharpite.probe.transient.{Probe.RunId}", "Transient dismissal")
    .UseBackend(WebViewBackend.System)
    .MainWindow(window => Probe.Configure(window, "main"))
    .CaptureFrontendErrors()
    .Build();
using var stop = new CancellationTokenSource();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: Windows transient focus ownership and trusted WebView2 Escape dismissal");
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
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
var verify = Probe.Verify(app, smoke, stop.Token);
try { app.Run(); }
finally
{
    stop.Cancel();
    verify.GetAwaiter().GetResult();
}

/// <summary>Records state from fixture pages and inspects only their fixture windows.</summary>
public static class Probe
{
    private const ushort Escape = 0x1B;
    private const uint Root = 2, Owner = 4;
    private const int MenuOrMove = 0x1E;
    private static readonly Dictionary<string, Page> pages = new(StringComparer.Ordinal)
    {
        ["main"] = new(), ["panel"] = new(), ["child"] = new(), ["escape"] = new()
    };

    internal static readonly string RunId = Guid.NewGuid().ToString("N");
    internal static bool IsHosted => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
        Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
        Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") == "ShadowNineX/Sharpite" &&
        (Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") is "push" or "workflow_dispatch");

    internal static WindowOptions Configure(WindowOptions options, string role) =>
        options.Size(360, 240).Title(Title(role)).Navigate($"/?{role}").Profile("fixture");

    /// <summary>Records initial load or unexpected reload of a fixture page.</summary>
    [JsFunction]
    public static void PageReady(string role)
    {
        var page = pages[role];
        Interlocked.Increment(ref page.Loads);
        page.Ready.TrySetResult();
    }

    /// <summary>Records focus on the fixture document's local button.</summary>
    [JsFunction]
    public static void PageFocused(string role) => pages[role].Focused.TrySetResult();

    /// <summary>Records an unmodified trusted Escape that reaches a fixture document.</summary>
    [JsFunction]
    public static void PageEscape(string role) => pages[role].Escape.TrySetResult();

    private static string Title(string role) => $"Sharpite transient dismissal {RunId} {role}";

    internal static async Task Verify(SharpiteApp app, SmokeTest smoke, CancellationToken token)
    {
        try
        {
            await pages["main"].Ready.Task.WaitAsync(token);
            smoke.Begin("the focus transient and its owned child to load");
            var main = app.MainWindow;
            var panel = await app.OpenWindowAsync("panel", options =>
                Configure(options, "panel").OwnedBy("main").HideOnFocusLost());
            var panelLife = new Lifecycle(panel);
            var child = await app.OpenWindowAsync("child", options => Configure(options, "child").OwnedBy("panel"));
            await pages["panel"].Ready.Task.WaitAsync(token);
            await pages["child"].Ready.Task.WaitAsync(token);

            smoke.WaitingFor("the fixture owner chain and focus transfers");
            var ownerChain = await OnUi(app, () => GetWindow(RequireWindow("child"), Owner) == RequireWindow("panel") &&
                GetWindow(RequireWindow("panel"), Owner) == RequireWindow("main"), token);
            Check(ownerChain, "The fixture HWND ownership chain did not match the probe.");
            var panelHandle = await OnUi(app, () => RequireWindow("panel"), token);
            await Activate(app, panel, "panel", token);
            await Activate(app, child, "child", token);
            // Hold focus in the owned child well past the Win32 dismissal timer interval.
            await Task.Delay(500, token);
            Check(await OnUi(app, () => GetForegroundWindow() == RequireWindow("child") &&
                IsWindowVisible(panelHandle), token), "The transient changed visibility or lost the owned child's foreground.");
            await Activate(app, main, "main", token);
            await CheckHidden(app, panel, "panel", panelHandle, panelLife, token);
            Console.WriteLine("CHECK: the owned child kept the focus transient visible and the native owner dismissed it");

            // Both peers are owned by the ordinary fixture, which remains visible if Escape dismisses its child.
            var escape = await app.OpenWindowAsync("escape", options =>
                Configure(options, "escape").OwnedBy("main").HideOnEscape());
            var escapeLife = new Lifecycle(escape);
            await pages["escape"].Ready.Task.WaitAsync(token);
            Check(await OnUi(app, () => GetWindow(RequireWindow("escape"), Owner) == RequireWindow("main") &&
                IsWindowVisible(RequireWindow("main")), token), "The Escape fixture has no visible fixture owner.");
            await Activate(app, panel, "panel", token);
            await Activate(app, escape, "escape", token);
            await CheckHidden(app, panel, "panel", panelHandle, panelLife, token);
            Console.WriteLine("CHECK: an unrelated fixture peer dismissed the reopened focus transient");

            smoke.WaitingFor("ordinary WebView2 to acknowledge a trusted Escape");
            var escapeHandle = await OnUi(app, () => RequireWindow("escape"), token);
            await Activate(app, main, "main", token);
            await SendEscape(app, main, "main", token);
            try { await pages["main"].Escape.Task.WaitAsync(TimeSpan.FromSeconds(6), token); }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("Windows accepted Escape but the ordinary WebView2 did not acknowledge a trusted key.");
            }
            Check((await main.GetStateAsync()).IsVisible, "An ordinary window hid after Escape.");
            Check((await escape.GetStateAsync()).IsVisible, "The Escape-only peer hid on focus loss.");
            Console.WriteLine("CHECK: trusted Escape reached the ordinary document without hiding it");

            smoke.WaitingFor("the focused Escape-enabled WebView2 window to hide");
            await Activate(app, escape, "escape", token);
            await SendEscape(app, escape, "escape", token);
            await CheckHidden(app, escape, "escape", escapeHandle, escapeLife, token);
            await Activate(app, escape, "escape", token);
            Check(await OnUi(app, () => RequireWindow("escape") == escapeHandle && IsWindowVisible(escapeHandle), token),
                "Showing the dismissed window did not restore its original HWND.");
            await Task.Delay(400, token);
            Check(Volatile.Read(ref pages["escape"].Loads) == 1 && !pages["escape"].Escape.Task.IsCompleted &&
                escapeLife.Intact, "Dismissal sent Escape to the page, closed the window or reloaded the page.");
            smoke.Pass();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { smoke.Fail(exception.Message); }
    }

    private static async Task Activate(SharpiteApp app, Window window, string role, CancellationToken token)
    {
        window.Show();
        for (int attempt = 0; attempt < 30; attempt++)
        {
            if (await OnUi(app, () =>
            {
                var target = RequireWindow(role);
                if (GetForegroundWindow() != target) SetForegroundWindow(target);
                return GetForegroundWindow() == target && IsWindowVisible(target);
            }, token)) return;
            await Task.Delay(100, token);
        }
        throw new InvalidOperationException($"SKIP: the runner did not activate fixture window '{role}'.");
    }

    private static async Task CheckHidden(SharpiteApp app, Window window, string role, nint original,
        Lifecycle life, CancellationToken token)
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            Check(life.Intact, $"Dismissal entered the '{role}' close lifecycle.");
            if (await OnUi(app, () =>
            {
                Check(RequireWindow(role) == original && app.Windows.Contains(window), $"Dismissal removed '{role}'.");
                return !IsWindowVisible(original);
            }, token))
            {
                Check(!(await window.GetStateAsync()).IsVisible, $"Managed visibility still reports '{role}' shown.");
                return;
            }
            await Task.Delay(100, token);
        }
        throw new InvalidOperationException($"The '{role}' window did not hide.");
    }

    private static async Task SendEscape(SharpiteApp app, Window window, string role, CancellationToken token)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            if (await OnUi(app, () => TrySendEscape(role), token)) return;
            // Ask only this fixture window to regain foreground. Do not select or send keys to a fallback window.
            window.Focus();
            await Task.Delay(100, token);
        }
        throw new InvalidOperationException($"SKIP: the runner did not focus the WebView2 child in '{role}'.");
    }

    private static bool TrySendEscape(string role)
    {
        if (!IsHosted) throw new PlatformNotSupportedException("Refusing desktop input outside the hosted runner.");
        if (!pages[role].Focused.Task.IsCompleted) return false;
        var target = RequireWindow(role);
        if (!HasBrowserFocus(target)) return false;
        int[] guardedKeys = [Escape, 0x10, 0x11, 0x12, 0x5B, 0x5C];
        if (guardedKeys.Any(key => GetAsyncKeyState(key) < 0))
            throw new InvalidOperationException("Refusing Escape while a key or modifier is already held.");

        Input[] pair = [Key(up: false), Key(up: true)];
        int size = Marshal.SizeOf<Input>();
        if (role == "escape")
        {
            nint owner = RequireWindow("main");
            Check(GetWindow(target, Owner) == owner && IsWindowVisible(owner), "Refusing input without the visible fixture owner.");
        }
        if (RequireWindow(role) != target || !HasBrowserFocus(target)) return false;
        uint accepted = SendInput((uint)pair.Length, pair, size);
        if (accepted == pair.Length) return true;
        if (accepted == 1 && RequireWindow(role) == target && HasBrowserFocus(target))
            SendInput(1, [pair[1]], size);
        throw new InvalidOperationException($"Windows accepted {accepted} of two Escape inputs for '{role}'.");
    }

    private static bool HasBrowserFocus(nint target)
    {
        if (GetForegroundWindow() != target || !IsWindowVisible(target) || !IsWindowEnabled(target)) return false;
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(0, ref info) && info.Active == target && (info.Flags & MenuOrMove) == 0 &&
            info.Focus != 0 && IsChild(target, info.Focus) && GetAncestor(info.Focus, Root) == target &&
            GetForegroundWindow() == target;
    }

    private static nint RequireWindow(string role)
    {
        string title = Title(role);
        nint target = FindWindow("SharpiteWindow", title);
        var observedTitle = new StringBuilder(160);
        if (target == 0 || GetWindowThreadProcessId(target, out uint process) != GetCurrentThreadId() ||
            process != Environment.ProcessId || GetAncestor(target, Root) != target ||
            GetWindowText(target, observedTitle, observedTitle.Capacity) != title.Length ||
            observedTitle.ToString() != title)
            throw new InvalidOperationException($"Could not verify the private '{role}' fixture window.");
        return target;
    }

    private static Task<T> OnUi<T>(SharpiteApp app, Func<T> inspect, CancellationToken token)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Dispatch(() =>
        {
            if (token.IsCancellationRequested)
            {
                result.TrySetCanceled(token);
                return;
            }
            try { result.TrySetResult(inspect()); }
            catch (Exception exception) { result.TrySetException(exception); }
        });
        return result.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Page
    {
        internal int Loads;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Focused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Escape = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lifecycle
    {
        private int closing, closed;
        internal Lifecycle(Window window)
        {
            window.Closing += (_, _) => Interlocked.Increment(ref closing);
            window.Closed += () => Interlocked.Increment(ref closed);
        }
        internal bool Intact => Volatile.Read(ref closing) == 0 && Volatile.Read(ref closed) == 0;
    }

    private static Input Key(bool up) =>
        new() { Type = 1, Details = new() { Keyboard = new() { Key = Escape, Flags = up ? 2U : 0U } } };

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
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string className, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder title, int maximum);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
'@

Set-Content -LiteralPath "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Transient dismissal probe</title>
<button type="button" autofocus>Keyboard focus</button>
<script type="module">
import { pageEscape, pageFocused, pageReady } from '/sharpite/bindings.js';
const role = location.search.slice(1);
const button = document.querySelector('button');
function reportFocus() {
  if (document.hasFocus() && document.activeElement === button) void pageFocused(role);
}
addEventListener('focus', () => { button.focus(); reportFocus(); });
button.addEventListener('focus', reportFocus);
addEventListener('keydown', event => {
  if (!event.isTrusted || event.repeat || event.key !== 'Escape' ||
      event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
  event.preventDefault();
  void pageEscape(role);
});
button.focus();
reportFocus();
await pageReady(role);
</script>
'@

$options = @('-m:1', '-p:UseSharedCompilation=false', '-v:q')
if ($NativeDirectory) { $options += "-p:_SpNative=$([IO.Path]::GetFullPath($NativeDirectory))" }
if ($ArtifactsPath) {
    $options += @('--artifacts-path', "$probe/build",
        "-p:_SpGenerator=$probe/build/bin/Sharpite.Generator/release/Sharpite.Generator.dll",
        "-p:_SpRunner=$probe/build/bin/Sharpite.Cli/release/Sharpite.Cli.dll")
}
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else { [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier }
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $rid --self-contained true -o $output @options
} else {
    $output = if ($ArtifactsPath) { "$probe/build/bin/TransientDismissalProbe/release" } else { "$probe/bin/Release/net11.0" }
    dotnet build $project -c Release @options
}
$exe = "$output/TransientDismissalProbe.exe"
if ($BuildOnly) { $exe; return }
if (!(Test-Path -LiteralPath "$output/sharpite_native.dll" -PathType Leaf)) {
    throw 'Build the architecture-matched Sharpite native adapter before running this probe.'
}
try {
    Invoke-SharpiteSmoke $exe @('--hosted-input', $rid) -TimeoutSeconds 80 -Environment @{
        WEBVIEW2_USER_DATA_FOLDER = "$probe/browser-profile"
    }
} catch {
    if ($_.Exception.Message.EndsWith(' exited with code 77.')) { exit 77 }
    throw
}
