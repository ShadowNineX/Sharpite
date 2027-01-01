#Requires -Version 7.3
param([switch] $BuildOnly, [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'The live cursor appearance probe requires a disposable GitHub-hosted Windows runner.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/cursor-appearance-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'CursorAppearanceProbe.csproj'
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Text;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
    throw new PlatformNotSupportedException("The live cursor appearance fixture requires a disposable hosted Windows machine.");
if (args.Length != 1 || args[0] != RuntimeInformation.RuntimeIdentifier)
    throw new InvalidOperationException($"Unexpected probe architecture {RuntimeInformation.RuntimeIdentifier}.");

using var app = SharpiteApp.CreateBuilder()
    .Identity($"org.sharpite.probe.cursorappearance.{Guid.NewGuid():N}", "Cursor appearance probe")
    .UseBackend(WebViewBackend.System)
    .CaptureFrontendErrors()
    .MainWindow(w => w.Title(Probe.MainCaption).Size(400, 280).Center())
    .Window("peer", w => w.Title(Probe.PeerCaption).Size(340, 260).Center().Navigate("/?peer"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: native Windows cursor shape and visibility over WebView2, peer isolation and CSS cursor restoration");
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
smoke.Begin("two WebView2 cursor fixtures");
var verification = Probe.Run(app, smoke, quit.Token);
try { app.Run(); }
finally
{
    quit.Cancel();
    verification.GetAwaiter().GetResult();
}

/// <summary>Measures the native cursor above known browser elements.</summary>
public static class Probe
{
    internal static readonly string MainCaption = $"Sharpite cursor main {Guid.NewGuid():N}";
    internal static readonly string PeerCaption = $"Sharpite cursor peer {Guid.NewGuid():N}";
    private static readonly TaskCompletionSource mainReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource peerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(bool, string), int> observed = new();

    /// <summary>Reports a ready top-level fixture document.</summary>
    [JsFunction]
    public static void Ready(bool peer) => (peer ? peerReady : mainReady).TrySetResult();

    /// <summary>Reports a trusted pointer movement and its CSS cursor.</summary>
    [JsFunction]
    public static void Moved(bool peer, string css) => observed.AddOrUpdate((peer, css), 1, (_, count) => count + 1);

    internal static async Task Run(SharpiteApp app, SmokeTest smoke, CancellationToken token)
    {
        try
        {
            await Task.WhenAll(mainReady.Task, peerReady.Task).WaitAsync(token);
            Point original = await Ui(app, () =>
            {
                if (!OnInputDesktop() || !GetCursorPos(out var point))
                    throw new InvalidOperationException("SKIP: the runner input desktop is unavailable.");
                return point;
            }, token);
            var main = app.MainWindow;
            var peer = app.GetWindow("peer");
            nint text = LoadCursorW(0, (nint)32513);
            nint link = LoadCursorW(0, (nint)32649);
            nint cross = LoadCursorW(0, (nint)32515);
            Check(text != 0 && link != 0 && cross != 0, "The native cursor resources were unavailable.");
            try
            {
                Point textPoint = await Hover(app, smoke, false, "text", token);
                await CheckCursor(app, smoke, textPoint, text, true, "ordinary WebView2 text cursor", token);
                Point linkPoint = await Hover(app, smoke, false, "pointer", token);
                await CheckCursor(app, smoke, linkPoint, link, true, "ordinary WebView2 link cursor", token);

                Check(await main.SetCursorIconAsync(WindowCursorIcon.Crosshair), "Crosshair request was refused.");
                await CheckCursor(app, smoke, linkPoint, cross, true, "crosshair over a stationary WebView2 link", token);
                textPoint = await Hover(app, smoke, false, "text", token);
                await CheckCursor(app, smoke, textPoint, cross, true, "crosshair over WebView2 text", token);

                Check(await main.SetCursorVisibleAsync(false), "Hide request was refused.");
                await CheckCursor(app, smoke, textPoint, 0, false, "hidden cursor over WebView2 text", token);
                Point peerPoint = await Hover(app, smoke, true, "pointer", token);
                await CheckCursor(app, smoke, peerPoint, link, true, "unaffected peer WebView2 link cursor", token, peer: true);
                linkPoint = await Hover(app, smoke, false, "pointer", token);
                await CheckCursor(app, smoke, linkPoint, 0, false, "owner hidden after returning from the peer", token);

                Check(await main.SetCursorVisibleAsync(true), "Show request was refused.");
                await CheckCursor(app, smoke, linkPoint, cross, true, "restored crosshair after showing", token);
                Check(await main.SetCursorIconAsync(null), "Cursor override clear was refused.");
                await CheckCursor(app, smoke, linkPoint, link, true, "restored WebView2 CSS link cursor", token);
                textPoint = await Hover(app, smoke, false, "text", token);
                await CheckCursor(app, smoke, textPoint, text, true, "restored WebView2 CSS text cursor", token);
            }
            finally
            {
                // Clear only the fixture override. Windows picks the normal
                // cursor of whatever window is at the original point.
                try
                {
                    bool visible = await main.SetCursorVisibleAsync(true).WaitAsync(TimeSpan.FromSeconds(4));
                    bool cleared = await main.SetCursorIconAsync(null).WaitAsync(TimeSpan.FromSeconds(4));
                    Check(visible && cleared, "Could not clear the fixture cursor override.");
                }
                finally
                {
                    Check(await Ui(app, () => OnInputDesktop() && SetCursorPos(original.X, original.Y) &&
                        GetCursorPos(out var restored) && restored == original, CancellationToken.None),
                        "Could not restore the original pointer position.");
                }
            }
            smoke.Pass();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { smoke.Fail(error.Message); }
    }

    private static async Task<Point> Hover(SharpiteApp app, SmokeTest smoke, bool peer, string css, CancellationToken token)
    {
        smoke.WaitingFor($"trusted {css} movement in the {(peer ? "peer" : "main")} WebView2");
        int previous = observed.GetValueOrDefault((peer, css));
        Point? target = null;
        for (int attempt = 0; attempt < 30 && target is null; attempt++)
        {
            target = await Ui(app, () => TryMove(peer ? PeerCaption : MainCaption, css == "pointer"), token);
            if (target is null) await Task.Delay(100, token);
        }
        if (target is not { } point)
            throw new InvalidOperationException("SKIP: the runner could not foreground an unobscured owned fixture.");
        for (int attempt = 0; attempt < 30; attempt++)
        {
            if (observed.GetValueOrDefault((peer, css)) > previous) return point;
            await Task.Delay(50, token);
        }
        throw new InvalidOperationException($"The owned WebView2 did not report trusted movement over its {css} element.");
    }

    private static Point? TryMove(string caption, bool link)
    {
        nint window = FindWindowW("SharpiteWindow", caption);
        if (!OnInputDesktop() || window == 0 || !IsWindowVisible(window) ||
            GetWindowThreadProcessId(window, out uint pid) != GetCurrentThreadId() || pid != Environment.ProcessId)
            return null;
        if (GetForegroundWindow() != window) SetForegroundWindow(window);
        if (GetForegroundWindow() != window || GetDpiForWindow(window) == 0 ||
            !GetClientRect(window, out var rect) || rect.Right - rect.Left < 16 || rect.Bottom - rect.Top < 16)
            return null;
        Point point = new(rect.Left + (rect.Right - rect.Left) * (link ? 3 : 1) / 4,
            rect.Top + (rect.Bottom - rect.Top) / 2);
        if (!ClientToScreen(window, ref point)) return null;
        if (GetCursorPos(out var current) && current == point) point.X++;
        if (GetAncestor(WindowFromPoint(point), 2) != window ||
            GetForegroundWindow() != window || !GetClipCursor(out var clip) ||
            point.X < clip.Left || point.X >= clip.Right || point.Y < clip.Top || point.Y >= clip.Bottom)
            return null;
        Check(SetCursorPos(point.X, point.Y), "Windows rejected pointer movement within the owned fixture.");
        return point;
    }

    private static async Task CheckCursor(SharpiteApp app, SmokeTest smoke, Point point, nint shape, bool visible,
        string stage, CancellationToken token, bool peer = false)
    {
        smoke.WaitingFor(stage);
        const int attempts = 30;
        string caption = peer ? PeerCaption : MainCaption;
        string? mismatch = null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            var (actual, ownedHit) = await Ui(app, () =>
            {
                var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
                Check(GetCursorInfo(ref info), "Could not read the native Windows cursor.");
                nint window = FindWindowW("SharpiteWindow", caption);
                bool owned = window != 0 && IsWindowVisible(window) &&
                    GetWindowThreadProcessId(window, out uint pid) == GetCurrentThreadId() && pid == Environment.ProcessId &&
                    GetForegroundWindow() == window && GetAncestor(WindowFromPoint(point), 2) == window && OnInputDesktop();
                return (info, owned);
            }, token);
            var reading = ClassifyCursor(actual, ownedHit, point, shape, visible);
            if (reading == CursorReading.Expected) return;
            if (reading == CursorReading.Mismatch)
                mismatch = $"native cursor flags={actual.Flags}, handle={actual.Cursor}, expected handle={shape}, " +
                    $"point={actual.Position}, expected point={point}, owned hit={ownedHit}.";
            if (attempt + 1 < attempts) await Task.Delay(50, token);
        }
        if (mismatch is null)
            throw new InvalidOperationException($"SKIP: {stage}: Windows reported CURSOR_SUPPRESSED (0x2) with a null handle " +
                $"on all {attempts} reads at the owned foreground point {point}.");
        throw new InvalidOperationException($"{stage}: {mismatch}");
    }

    private enum CursorReading { Expected, Suppressed, Mismatch }

    private static CursorReading ClassifyCursor(CursorInfo actual, bool ownedHit, Point point, nint shape, bool visible)
    {
        const uint showing = 1, suppressed = 2;
        if (!ownedHit || actual.Position != point) return CursorReading.Mismatch;
        if (actual.Flags == suppressed && actual.Cursor == 0) return CursorReading.Suppressed;
        return actual.Flags == (visible ? showing : 0) && actual.Cursor == shape
            ? CursorReading.Expected : CursorReading.Mismatch;
    }

    private static Task<T> Ui<T>(SharpiteApp app, Func<T> work, CancellationToken token)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Dispatch(() =>
        {
            if (token.IsCancellationRequested)
            {
                result.TrySetCanceled(token);
                return;
            }
            try { result.TrySetResult(work()); }
            catch (Exception error) { result.TrySetException(error); }
        });
        return result.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
    }

    private static bool OnInputDesktop()
    {
        nint current = GetThreadDesktop(GetCurrentThreadId());
        nint input = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (input == 0) return false;
        try
        {
            var a = new StringBuilder(256);
            var b = new StringBuilder(256);
            const int name = 2; // UOI_NAME
            return current != 0 && (current == input ||
                (GetUserObjectInformationW(current, name, a, a.Capacity * sizeof(char), out _) &&
                 GetUserObjectInformationW(input, name, b, b.Capacity * sizeof(char), out _) &&
                 string.Equals(a.ToString(), b.ToString(), StringComparison.OrdinalIgnoreCase)));
        }
        finally { CloseDesktop(input); }
    }

    private static void Check(bool success, string failure)
    {
        if (!success) throw new InvalidOperationException(failure);
    }

    [StructLayout(LayoutKind.Sequential)] private record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private record struct Rect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo
    {
        public int Size;
        public uint Flags;
        public nint Cursor;
        public Point Position;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder name, int bytes, out int needed);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string className, string title);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint LoadCursorW(nint module, nint name);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out Rect clip);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
}
'@
Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Cursor appearance probe</title>
<style>
html, body { height: 100%; margin: 0; }
body { display: flex; }
p, a { align-content: center; flex: 1; margin: 0; text-align: center; }
p { cursor: text; }
a { cursor: pointer; }
</style>
<p>Text cursor</p><a href="#link">Link cursor</a>
<script type="module">
import { moved, ready } from '/sharpite/bindings.js';
const peer = location.search === '?peer';
document.addEventListener('pointermove', event => {
    if (event.isTrusted && event.pointerType === 'mouse')
        void moved(peer, getComputedStyle(event.target).cursor);
});
await ready(peer);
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
$exe = "$output/CursorAppearanceProbe.exe"
if ($BuildOnly) { $exe; return }
try {
    Invoke-SharpiteSmoke $exe @($rid) -TimeoutSeconds 80
} catch {
    if ($_.Exception.Message.EndsWith(' exited with code 77.')) { exit 77 }
    throw
}
