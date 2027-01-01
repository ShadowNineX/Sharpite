#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [string] $ArtifactsPath,
    [string] $NativeDirectory,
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
$artifacts = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { Join-Path $root 'artifacts' }
$probe = Join-Path $artifacts "native-child-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'NativeChildProbe.csproj'
$projectXml = Get-Content -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root))
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Native child probe</title>
<button type="button" style="position:fixed;inset:0;width:100%;height:100%">Input probe</button>
<script type="module">
import { pointerClicked, pointerPhase, pointerReady } from '/sharpite/bindings.js';
const embedded = location.search === '?embedded';
for (const phase of ['pointerdown', 'pointerup']) {
    document.addEventListener(phase, event => {
        if (event.isTrusted && event.button === 0) void pointerPhase(embedded, phase);
    }, { capture: true });
}
document.querySelector('button').addEventListener('click', event => {
    if (event.isTrusted && event.button === 0) void pointerClicked(embedded);
});
await pointerReady(embedded);
</script>
'@
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

var architecture = args.FirstOrDefault(value => value.StartsWith("--architecture=", StringComparison.Ordinal));
if (architecture is not null &&
    !architecture["--architecture=".Length..].Equals(RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
    throw new PlatformNotSupportedException($"Expected {architecture}, got {RuntimeInformation.ProcessArchitecture}.");
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.nativechild.PROBE_ID", "Native child probe")
    .CaptureFrontendErrors().MainWindow(w => w.Title("Native child main PROBE_ID"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null) { Console.WriteLine("PASS: native child relation and forced cleanup, including an early-destroyed peer"); Environment.ExitCode = 0; }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += Probe.Ready;
smoke.Begin("main window");
app.Run();

/// <summary>Exercises a borrowed native child on the application's UI thread.</summary>
public static partial class Probe
{
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    private static nint parent;
    private static int closing, closed;
    private static bool pendingReady;
    private const string ChildTitle = "Native child child PROBE_ID";
    private const string ParentTitle = "Native child parent PROBE_ID";
    private static bool CheckPointerInput => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";
    private static readonly TaskCompletionSource peerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource childReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource clicked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int childClicks, peerClicks, childDowns, childUps, peerDowns, peerUps;
    private static string inputTarget = "none";

    /// <summary>Indicates that the document installed its pointer listener.</summary>
    [JsFunction]
    public static void PointerReady(bool embedded) => (embedded ? childReady : peerReady).TrySetResult();

    /// <summary>Records trusted primary pointer phases for failure diagnostics.</summary>
    [JsFunction]
    public static void PointerPhase(bool embedded, string phase)
    {
        if (phase == "pointerdown")
            Interlocked.Increment(ref (embedded ? ref childDowns : ref peerDowns));
        else if (phase == "pointerup")
            Interlocked.Increment(ref (embedded ? ref childUps : ref peerUps));
    }

    /// <summary>Records a trusted primary-button click from the input probe.</summary>
    [JsFunction]
    public static void PointerClicked(bool embedded)
    {
        int count = embedded ? Interlocked.Increment(ref childClicks) : Interlocked.Increment(ref peerClicks);
        if (CheckPointerInput && (!embedded || count != 1))
            Smoke.Fail("A trusted click reached the peer or was dispatched more than once.");
        clicked.TrySetResult();
    }

    internal static void Ready(Window window)
    {
        try
        {
            if (window.Name == "main")
            {
                parent = MakeParent();
                var child = App.OpenWindow("child", w => w.Title(ChildTitle).Navigate("/?embedded")
                    .EmbedInNativeWindow(parent, 11, 13, 80, 60));
                child.Closing += (_, e) => { closing++; e.Cancel = true; };
                child.Closed += () => closed++;
                Smoke.WaitingFor("embedded WebView2 page");
            }
            else if (window.Name == "child")
            {
                var child = FindWindowEx(parent, 0, "SharpiteWindow", ChildTitle);
                if (child == 0 || GetParent(child) != parent ||
                    (GetWindowLong(child, -16) & 0x40000000) == 0 || window.Owner is not null)
                    throw new InvalidOperationException("The window was not a native child of the requested parent.");
                CheckBounds(child, 11, 13, 80, 60);
                if (!window.SetNativeChildBoundsAsync(17, 19, 70, 50).GetAwaiter().GetResult()) throw new InvalidOperationException("Could not resize child.");
                CheckBounds(child, 17, 19, 70, 50);
                if (window.SetFullscreenOnMonitorAsync(0, 0).GetAwaiter().GetResult() ||
                    window.SetAlwaysOnBottomAsync(true).GetAwaiter().GetResult() ||
                    window.SetMaximizableAsync(true).GetAwaiter().GetResult())
                    throw new InvalidOperationException("A top-level operation accepted an embedded child.");
                if ((GetWindowLong(child, -16) & 0x40000000) == 0)
                    throw new InvalidOperationException("A window operation removed WS_CHILD.");
                _ = VerifyPages(window, child);
            }
            else if (window.Name == "pending") pendingReady = true;
        }
        catch (Exception ex) { Smoke.Fail(ex.Message); }
    }

    private static void VerifyCleanup()
    {
        if (!DestroyWindow(parent)) throw new InvalidOperationException("Could not destroy the disposable parent.");
        parent = 0;
        if (closing != 0 || closed != 1 || App.TryGetWindow("child", out _))
            throw new InvalidOperationException("Native child destruction did not force one clean child close.");
        parent = MakeParent();
        var pending = App.OpenWindow("pending", w => w.EmbedInNativeWindow(parent, 11, 13, 80, 60));
        pending.Closing += (_, _) => closing++;
        pending.Closed += () => closed++;
        if (pendingReady) throw new InvalidOperationException("The early-destroy scenario already reached ready.");
        if (!DestroyWindow(parent)) throw new InvalidOperationException("Could not destroy the second owner.");
        parent = 0;
        if (closing != 0 || closed != 2 || App.TryGetWindow("pending", out _))
            throw new InvalidOperationException("Early native child destruction did not retire the pending window.");
        Smoke.WaitingFor("late WebView2 callbacks");
        _ = VerifyLateCallbacks();
    }

    private static async Task VerifyPages(Window window, nint child)
    {
        string stage = "child and peer pointer listeners";
        try
        {
            Smoke.WaitingFor(stage);
            await Task.WhenAll(childReady.Task, peerReady.Task).WaitAsync(TimeSpan.FromSeconds(8));
            await OnUi(() => { VerifyVisibility(window, child); return true; });
            if (CheckPointerInput) await VerifyHostedClick(child);
            await OnUi(() => { VerifyCleanup(); return true; });
        }
        catch (TimeoutException)
        {
            Smoke.Fail($"Timed out waiting for {stage} (child ready={childReady.Task.IsCompletedSuccessfully}, peer ready={peerReady.Task.IsCompletedSuccessfully}).");
        }
        catch (Exception ex) { Smoke.Fail(ex.ToString()); }
    }

    private static void VerifyVisibility(Window window, nint child)
    {
        Smoke.WaitingFor("embedded controller visibility");
        var browser = GetWindow(child, 5); // GW_CHILD
        if (browser == 0 || GetParent(browser) != child)
            throw new InvalidOperationException("The embedded browser HWND was not a direct child of the frame.");
        var renderer = FindRenderer(browser);
        if (renderer == 0)
            Console.WriteLine("SKIP: the browser's window tree did not expose a recognized renderer HWND");

        Check(false, "initially hidden borrowed parent");
        ShowParent();
        Check(true, "shown borrowed parent");
        window.Hide();
        Check(false, "explicitly hidden embedded child");
        ShowWindow(parent, 0); // SW_HIDE
        ShowParent();
        Check(false, "explicitly hidden child after a borrowed parent visibility cycle");
        window.Show();
        Check(true, "reshown embedded child");
        if (!CheckPointerInput && GetForegroundWindow() == parent)
            throw new InvalidOperationException("The local visibility check activated its borrowed parent.");
        Console.WriteLine("PASS: showing the borrowed parent and hiding or showing its child controlled the embedded browser");

        void ShowParent() => ShowWindow(parent, CheckPointerInput ? 5 : 4); // SW_SHOW or SW_SHOWNOACTIVATE

        void Check(bool visible, string stage)
        {
            bool? rendererVisible = renderer == 0 ? null : IsWindowVisible(renderer);
            if (IsWindowVisible(child) != visible || IsWindowVisible(browser) != visible ||
                rendererVisible is { } actual && actual != visible)
                throw new InvalidOperationException($"Unexpected embedded visibility with {stage}: " +
                    $"frame={IsWindowVisible(child)}, browser={IsWindowVisible(browser)}, renderer={rendererVisible}; expected {visible}.");
        }
    }

    private static nint FindRenderer(nint top)
    {
        var name = new System.Text.StringBuilder(100);
        for (var child = GetWindow(top, 5); child != 0; child = GetWindow(child, 2)) // GW_CHILD, GW_HWNDNEXT
        {
            if (GetClassName(child, name, name.Capacity) != 0 && name.ToString() == "Chrome_RenderWidgetHostHWND")
                return child;
            var renderer = FindRenderer(child);
            if (renderer != 0) return renderer;
        }
        return 0;
    }

    private static async Task VerifyHostedClick(nint child)
    {
        Smoke.WaitingFor("foreground and hit-tested embedded child");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (!await OnUi(() => TryClick(child, timeout.Token)))
            {
                await Task.Delay(75, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Console.WriteLine("SKIP: native child pointer input could not acquire the hosted foreground and hit target");
            return;
        }
        Smoke.WaitingFor("trusted embedded WebView2 click");
        try { await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException($"Timed out after SendInput at {inputTarget}. " +
                $"Trusted down/up/click counts: child={childDowns}/{childUps}/{childClicks}, peer={peerDowns}/{peerUps}/{peerClicks}.", ex);
        }
        if (Volatile.Read(ref childClicks) != 1 || Volatile.Read(ref peerClicks) != 0)
            throw new InvalidOperationException($"Trusted click counts were child={childClicks}, peer={peerClicks}.");
        Console.WriteLine("PASS: native child routed one trusted pointer click to the embedded WebView2 page only");
    }

    private static Task<T> OnUi<T>(Func<T> callback)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Dispatch(() =>
        {
            try { result.TrySetResult(callback()); }
            catch (Exception ex) { result.TrySetException(ex); }
        });
        return result.Task;
    }

    private static bool TryClick(nint child, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CheckPointerInput) throw new InvalidOperationException("Pointer injection requires a disposable hosted Windows runner.");
        if (FindWindowEx(parent, 0, "SharpiteWindow", ChildTitle) != child || GetParent(child) != parent)
            throw new InvalidOperationException("The original native child no longer belongs to the probe parent.");
        if (GetForegroundWindow() != parent) SetForegroundWindow(parent);
        if (GetForegroundWindow() != parent || !GetWindowRect(child, out var rect)) return false;
        var point = new Point { X = rect.Left + (rect.Right - rect.Left) / 2, Y = rect.Top + (rect.Bottom - rect.Top) / 2 };
        if (!HitChild() || !SetCursorPos(point.X, point.Y)) return false;
        if (!GetCursorPos(out var cursor) || cursor.X != point.X || cursor.Y != point.Y ||
            GetForegroundWindow() != parent || !HitChild()) return false;
        if ((GetAsyncKeyState(0x01) & 0x8000) != 0)
            throw new InvalidOperationException("Refusing to inject while the primary mouse button is pressed.");
        if (Volatile.Read(ref childClicks) != 0 || Volatile.Read(ref peerClicks) != 0)
            throw new InvalidOperationException("A trusted click arrived before the fixture injected input.");

        Input[] input = [new() { Mouse = new() { Flags = 2 } }, new() { Mouse = new() { Flags = 4 } }];
        int size = Marshal.SizeOf<Input>();
        token.ThrowIfCancellationRequested();
        uint accepted = SendInput((uint)input.Length, input, size);
        if (accepted == input.Length) return true;
        if (accepted == 1) SendInput(1, [input[1]], size);
        throw new InvalidOperationException($"Windows accepted {accepted} of {input.Length} probe mouse inputs.");

        bool HitChild()
        {
            nint hit = WindowFromPoint(point);
            inputTarget = hit == child ? "Sharpite child frame" : $"child descendant HWND 0x{hit:X}";
            return hit == child || IsChild(child, hit);
        }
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
        const uint noActivate = 0x08000000;
        var result = CreateWindowEx(CheckPointerInput ? 0 : noActivate, "STATIC", ParentTitle, 0x00CF0000,
            0, 0, 200, 150, 0, 0, 0, 0);
        return result != 0 ? result : throw new InvalidOperationException("Could not create the disposable owner.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint ExtraInfo;
    }
    private static void CheckBounds(nint child, int x, int y, int width, int height)
    {
        if (!GetWindowRect(child, out var rect)) throw new InvalidOperationException("GetWindowRect failed.");
        var point = new Point { X = rect.Left, Y = rect.Top };
        if (!ScreenToClient(parent, ref point)) throw new InvalidOperationException("ScreenToClient failed.");
        int dpi = (int)GetDpiForWindow(parent);
        int Scale(int value) => (value * dpi + 48) / 96;
        if (point.X != Scale(x) || point.Y != Scale(y) || rect.Right - rect.Left != Scale(width) || rect.Bottom - rect.Top != Scale(height))
            throw new InvalidOperationException($"Unexpected child bounds: {point.X},{point.Y} {rect.Right - rect.Left}x{rect.Bottom - rect.Top}, DPI {dpi}.");
    }
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint window, out Rect rect);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ScreenToClient(nint window, ref Point point);
    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint owner, nint menu, nint instance, nint parameter);
    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint after, string className, string title);
    [LibraryImport("user32.dll")]
    private static partial nint GetParent(nint window);
    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, System.Text.StringBuilder name, int maximum);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowLong(nint window, int index);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);
    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32.dll")]
    private static partial nint WindowFromPoint(Point point);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsChild(nint parentWindow, nint child);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint SendInput(uint count, [In] Input[] inputs, int size);
}
'@).Replace('PROBE_ID', $id))
$arguments = @()
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output --artifacts-path "$probe/build" -m:1 -p:UseSharedCompilation=false -p:AllowUnsafeBlocks=true -v:q
    $arguments += "--architecture=$($RuntimeIdentifier.Substring(4))"
} else {
    $output = "$probe/output"
    dotnet build $project -c Release -o $output --artifacts-path "$probe/build" -m:1 -p:UseSharedCompilation=false -p:AllowUnsafeBlocks=true -v:q
}
$exe = "$output/NativeChildProbe.exe"
if ($BuildOnly) { $exe; return }
if ($NativeDirectory) {
    Copy-Item -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll') -Destination $output
}
$profile = Join-Path $probe 'profile'
New-Item -ItemType Directory -Path $profile | Out-Null
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = $profile }
