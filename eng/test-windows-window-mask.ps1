#Requires -Version 7.3
param(
    [switch] $WithLocalProfile,
    [switch] $BuildOnly,
    [switch] $DynamicFirst,
    [switch] $InPrivate,
    [switch] $DragMode,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier,
    [string] $NativeDirectory,
    [string] $ArtifactsPath = $env:CODEX_BUILD_OUT
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'The live window-mask fixture requires Windows and WebView2.' }
if (!$BuildOnly -and !$WithLocalProfile -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Pass -WithLocalProfile to test only the fixture windows on this desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else { [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier }
if (!$NativeDirectory) { $NativeDirectory = Join-Path $root "artifacts/native/$rid" }
if (!$BuildOnly) { $native = (Resolve-Path -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll')).Path }
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root 'artifacts' }
$probe = Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "window-mask-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/profile" | Out-Null
$project = "$probe/WindowMaskProbe.csproj"
$projectXml = Get-Content -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root))

# Two 3x2 RGBA masks with distinct RGB channels and permuted 0, 128 and 255 alpha.
[IO.File]::WriteAllBytes("$probe/startup.png", [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAYAAACddGYaAAAAIElEQVR4nAXBAQEAAAiAIJc4sQ0N7YsBIY3bGWGNdO4Dm+QMQcb/6YEAAAAASUVORK5CYII='))
[IO.File]::WriteAllBytes("$probe/replacement.png", [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAYAAACddGYaAAAAIElEQVR4nGP4zyD3/3+eXMP/O3IMDP8Z5Br+58n9B3EAo+AMQUxSg/8AAAAASUVORK5CYII='))
# Keep the PNG signature so the malformed image reaches the native decoder.
[IO.File]::WriteAllBytes("$probe/invalid.png", [byte[]]@(137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82))
Set-Content -LiteralPath "$probe/frontend/index.html" @'
<!doctype html>
<meta charset="utf-8">
<title>Live WebView2 PNG mask</title>
<style>
html { background: rgb(0, 255, 0); }
button { position: fixed; inset: 0; width: 100%; height: 100%; border: 0; background: transparent; }
</style>
<button type="button" aria-label="Mask input target"></button>
<script type="module">
import { markReady, reportClick, reportWheel } from '/sharpite/bindings.js';
const button = document.querySelector('button');
button.addEventListener('click', event => {
    document.documentElement.style.background = 'rgb(255, 0, 0)';
    void reportClick(event.isTrusted, event.clientX, event.clientY);
});
button.addEventListener('wheel', event => {
    void reportWheel(event.isTrusted, event.clientX, event.clientY, event.deltaY);
});
await markReady(devicePixelRatio);
</script>
'@
Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

string id = Guid.NewGuid().ToString("N");
string title = "PNG mask fixture " + id;
if (RuntimeInformation.RuntimeIdentifier != args[0]) throw new InvalidOperationException("The mask fixture architecture did not match.");
string startup = args[1], replacement = args[2], invalid = args[3];
bool dynamicFirst = args.Contains("--dynamic-first");
bool inPrivate = args.Contains("--inprivate");
bool dragMode = args.Contains("--drag-mode");
using var app = SharpiteApp.CreateBuilder().Identity("org.sharpite.probe.windowmask." + id, "Window mask probe")
    .UseBackend(WebViewBackend.System)
    .MainWindow(w => w.Title(title).Size(400, 300).Center().Borderless()
        .UseWindowsMask(dynamicFirst ? null : startup, draggable: dragMode).UsePrivateBrowserSession(inPrivate))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 40, error =>
{
    if (error is null)
    {
        Console.WriteLine(dragMode
            ? "PASS: live Sharpite WebView2 masked drag mode reported HTCAPTION for an occupied pixel and let the zero-alpha point reach the owned backdrop"
            : "PASS: live Sharpite WebView2 window preserved the document across PNG alpha, backdrop hit testing, trusted input, mask replacement, rejection and reset");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var main = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
app.WindowReady += window => main.TrySetResult(window);
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("the masked window and its HTML input target");
_ = Verify();
app.Run();

async Task Verify()
{
    OwnedBackdrop? owned = null;
    try
    {
        Window window = await main.Task;
        double scale = await MaskInput.Ready.Task;
        if (!double.IsFinite(scale) || scale <= 0) throw new InvalidOperationException("The page did not report a valid device scale.");
        owned = await OnUi(() => new OwnedBackdrop(title));
        byte[] first = [0, 128, 255, 255, 0, 128];
        byte[] second = [255, 128, 0, 128, 255, 0];
        byte[] clear = [255, 255, 255, 255, 255, 255];
        if (dynamicFirst)
        {
            await WaitForFrame("unmasked green page before first set", clear, red: false);
            if (!await window.SetWindowsMaskAsync(startup)) throw new InvalidOperationException("The first dynamic PNG was rejected.");
        }
        await WaitForFrame(dynamicFirst ? "first dynamic green mask" : "startup green mask", first, red: false);
        if (dragMode)
        {
            await OnUi(() => { owned.VerifyCaptionHit(); owned.Dispose(); return true; });
            owned = null;
            smoke.Pass();
            return;
        }

        var click = await OnUi(() => owned.Click(1));
        await OnUi(() => owned.Click(0));
        var report = await MaskInput.Click.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!report.Trusted || Math.Abs(report.X * scale - click.X) > scale || Math.Abs(report.Y * scale - click.Y) > scale)
            throw new InvalidOperationException($"Expected a trusted DOM click at ({click.X},{click.Y}), got ({report.X},{report.Y}) at scale {scale}.");
        await OnUi(() =>
        {
            owned.Wheel(0);
            owned.Wheel(1);
            return true;
        });
        var wheel = await MaskInput.Wheel.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!wheel.Trusted || wheel.Delta <= 0 || Math.Abs(wheel.X * scale - click.X) > scale || Math.Abs(wheel.Y * scale - click.Y) > scale)
            throw new InvalidOperationException($"Expected trusted downward wheel input at ({click.X},{click.Y}), got ({wheel.X},{wheel.Y}) delta {wheel.Delta} at scale {scale}.");
        await WaitForFrame("live red mask after click", first, red: true);
        await OnUi(() =>
        {
            if (owned.BackdropClicks != 1) throw new InvalidOperationException("The zero-alpha click did not reach the backdrop exactly once.");
            return true;
        });

        if (await window.SetWindowsMaskAsync(invalid)) throw new InvalidOperationException("The malformed PNG was accepted.");
        await WaitForFrame("original mask after malformed PNG", first, red: true);
        if (!await window.SetWindowsMaskAsync(replacement)) throw new InvalidOperationException("The replacement PNG was rejected.");
        await WaitForFrame("replacement PNG mask", second, red: true);
        var oldSize = await OnUi(owned.Size);
        window.SetSize(460, 340);
        await OnUi(() =>
        {
            if (owned.Size() == oldSize) throw new InvalidOperationException("The masked window did not resize.");
            owned.FitToFrame();
            return true;
        });
        await WaitForFrame("replacement PNG after resize", second, red: true);
        if (!await window.SetWindowsMaskAsync(null)) throw new InvalidOperationException("The reset to an unmasked window failed.");
        await WaitForFrame("unmasked red page", clear, red: true);
        if (Volatile.Read(ref MaskInput.Clicks) != 1 || Volatile.Read(ref MaskInput.Wheels) != 1)
            throw new InvalidOperationException("The document received extra click or wheel events.");
        await OnUi(() => { owned.Dispose(); return true; });
        owned = null;
        smoke.Pass();

        async Task WaitForFrame(string stage, byte[] alpha, bool red)
        {
            smoke.WaitingFor(stage);
            string? mismatch = null;
            for (int attempt = 0; attempt < 75; attempt++)
            {
                mismatch = await OnUi(() => owned!.ReadFrame(alpha, red, checkPixels: !dragMode));
                if (mismatch is null) return;
                await Task.Delay(50);
            }
            throw new InvalidOperationException($"{stage}: {mismatch}");
        }
    }
    catch (Exception exception)
    {
        if (owned is not null) await OnUi(() => { owned.Dispose(); return true; });
        smoke.Fail(exception.ToString());
    }
}

Task<T> OnUi<T>(Func<T> action)
{
    var completed = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    app.Dispatch(() =>
    {
        try { completed.SetResult(action()); }
        catch (Exception exception) { completed.SetException(exception); }
    });
    return completed.Task;
}

/// <summary>Records only the fixture page's own input events.</summary>
public static class MaskInput
{
    internal static readonly TaskCompletionSource<double> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly TaskCompletionSource<(bool Trusted, double X, double Y)> Click = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly TaskCompletionSource<(bool Trusted, double X, double Y, double Delta)> Wheel = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static int Clicks, Wheels;

    /// <summary>Reports the device scale of the ready fixture page.</summary>
    [JsFunction]
    public static void MarkReady(double scale) => Ready.TrySetResult(scale);

    /// <summary>Reports the fixture button's click and its page coordinates.</summary>
    [JsFunction]
    public static void ReportClick(bool trusted, double x, double y)
    {
        Interlocked.Increment(ref Clicks);
        Click.TrySetResult((trusted, x, y));
    }

    /// <summary>Reports trusted wheel input and its signed delta at the fixture button.</summary>
    [JsFunction]
    public static void ReportWheel(bool trusted, double x, double y, double delta)
    {
        Interlocked.Increment(ref Wheels);
        Wheel.TrySetResult((trusted, x, y, delta));
    }
}

internal sealed class OwnedBackdrop : IDisposable
{
    private const int NoMove = 2, NoSize = 1, NoActivate = 0x10, ShowWindow = 0x40;
    private const uint MouseMove = 0x200, LeftDown = 0x201, LeftUp = 0x202, MouseWheel = 0x20a;
    private const uint Blue = 0x00ff0000;
    private readonly nint frame, brush, instance;
    private readonly string className = "SharpiteMaskBackdrop" + Guid.NewGuid().ToString("N");
    private readonly WindowProc windowProc;
    private nint backdrop;
    private bool retriedPlacement;
    internal int BackdropClicks { get; private set; }

    internal OwnedBackdrop(string title)
    {
        frame = FindWindow("SharpiteWindow", title);
        RequireOwned(frame);
        instance = GetModuleHandle(null);
        brush = CreateSolidBrush(Blue);
        windowProc = OnMessage;
        var type = new WindowClass
        {
            Procedure = Marshal.GetFunctionPointerForDelegate(windowProc), Instance = instance,
            Background = brush, Name = className,
        };
        if (brush == 0 || RegisterClass(in type) == 0)
        {
            if (brush != 0) DeleteObject(brush);
            throw new InvalidOperationException("The fixture could not register its blue backdrop window.");
        }
        try
        {
            const uint topmostToolNoActivate = 0x08000088, popup = 0x80000000;
            backdrop = CreateWindowEx(topmostToolNoActivate, className, "Owned mask fixture backdrop", popup,
                0, 0, 0, 0, 0, 0, instance, 0);
            RequireOwned(backdrop);
            FitToFrame();
        }
        catch { Dispose(); throw; }
    }

    internal void FitToFrame()
    {
        (Point origin, Rect bounds) = Geometry();
        if (!SetWindowPos(frame, -1, 0, 0, 0, 0, NoSize | NoMove | NoActivate) ||
            !SetWindowPos(backdrop, frame, origin.X, origin.Y, bounds.Right, bounds.Bottom, NoActivate | ShowWindow))
            throw new InvalidOperationException("The fixture could not align its backdrop and WebView2 window.");
        if (!InvalidateRect(backdrop, 0, true) || !UpdateWindow(backdrop))
            throw new InvalidOperationException("The fixture could not repaint its owned backdrop.");
    }

    internal (int Width, int Height) Size()
    {
        (_, Rect bounds) = Geometry();
        return (bounds.Right, bounds.Bottom);
    }

    internal string? ReadFrame(byte[] alpha, bool red, bool checkPixels)
    {
        (Point origin, Rect bounds) = Geometry();
        if (CheckRegion(origin, bounds, alpha) is { } regionProblem) return regionProblem;
        for (int i = 0; i < alpha.Length; i++)
        {
            Point local = SamplePoint(bounds, i);
            Point screen = new(origin.X + local.X, origin.Y + local.Y);
            nint expectedHit = alpha[i] == 0 ? backdrop : frame;
            nint hit = WindowFromPhysicalPoint(screen);
            if (hit != expectedHit)
            {
                string problem = $"native region matched, but sample {i} at ({screen.X},{screen.Y}) " +
                    $"hit {Describe(hit)} instead of {Role(expectedHit)}; on-monitor={MonitorFromPoint(screen, 0) != 0}; " +
                    $"frame={Describe(frame)}; backdrop={Describe(backdrop)}; foreground={Describe(GetForegroundWindow())}";
                nint targetRoot = GetAncestor(hit, 2);
                if (!retriedPlacement && targetRoot != frame && targetRoot != backdrop)
                {
                    retriedPlacement = true;
                    Console.WriteLine($"Retrying the fixture's placement once: {problem}");
                    MoveToAlternateWorkAreaPoint();
                    FitToFrame();
                }
                return problem;
            }
            if (!checkPixels) continue;
            uint actual = ReadPixel(screen);
            int amount = alpha[i];
            uint expected = (uint)((255 - amount) << 16 | (red ? amount : amount << 8));
            if (!Near(actual, expected)) return $"native region and hit matched, but sample {i} was BGR 0x{actual:X6}, expected 0x{expected:X6}";
        }
        return null;
    }

    private string? CheckRegion(Point origin, Rect bounds, byte[] alpha)
    {
        RequireOwned(frame);
        if (!GetWindowRect(frame, out Rect outer)) throw new InvalidOperationException("The masked window bounds were unavailable.");
        nint actual = CreateRectRgn(0, 0, 0, 0);
        nint expected = CreateRectRgn(0, 0, 0, 0);
        nint cell = CreateRectRgn(0, 0, 0, 0);
        try
        {
            if (actual == 0 || expected == 0 || cell == 0) throw new InvalidOperationException("Could not allocate private fixture regions.");
            int kind = GetWindowRgn(frame, actual);
            if (alpha.All(value => value == 255))
                return kind == 0 ? null : $"the unmasked window still has a native region of type {kind}";
            if (kind == 0) return "the masked window has no native region";

            int offsetX = origin.X - outer.Left, offsetY = origin.Y - outer.Top;
            // A mask cell covers the destination pixels whose centers map into it.
            static int Boundary(int cell, int length, int divisions) => (int)Math.Ceiling((double)cell * length / divisions - 0.5);
            for (int i = 0; i < alpha.Length; i++)
            {
                if (alpha[i] == 0) continue;
                int column = i % 3, row = i / 3;
                if (!SetRectRgn(cell, offsetX + Boundary(column, bounds.Right, 3), offsetY + Boundary(row, bounds.Bottom, 2),
                    offsetX + Boundary(column + 1, bounds.Right, 3), offsetY + Boundary(row + 1, bounds.Bottom, 2)) ||
                    CombineRgn(expected, expected, cell, 2) == 0)
                    throw new InvalidOperationException("Could not construct the expected native mask region.");
            }
            if (EqualRgn(actual, expected)) return null;
            GetRgnBox(actual, out Rect actualBox);
            GetRgnBox(expected, out Rect expectedBox);
            return $"native region of type {kind} has different pixels (bounds {actualBox}, expected {expectedBox})";
        }
        finally
        {
            if (cell != 0) DeleteObject(cell);
            if (expected != 0) DeleteObject(expected);
            if (actual != 0) DeleteObject(actual);
        }
    }

    private void MoveToAlternateWorkAreaPoint()
    {
        const uint getWorkArea = 0x0030;
        if (!SystemParametersInfo(getWorkArea, 0, out Rect work, 0) || !GetWindowRect(frame, out Rect outer))
            throw new InvalidOperationException("Could not locate an on-screen position for the owned fixture.");
        static int Alternate(int first, int last, int start, int end)
        {
            int space = Math.Max(0, last - first - (end - start));
            int inset = Math.Min(16, space / 2);
            return first + (start + end >= first + last ? inset : space - inset);
        }
        int x = Alternate(work.Left, work.Right, outer.Left, outer.Right);
        int y = Alternate(work.Top, work.Bottom, outer.Top, outer.Bottom);
        if (!SetWindowPos(frame, -1, x, y, 0, 0, NoSize | NoActivate))
            throw new InvalidOperationException("Could not move the owned fixture without activating it.");
    }

    internal Point Click(int sample)
    {
        (Point origin, Rect bounds) = Geometry();
        Point local = SamplePoint(bounds, sample);
        nint target = WindowFromPhysicalPoint(new(origin.X + local.X, origin.Y + local.Y));
        nint expected = sample == 0 ? backdrop : frame;
        if (target != expected) throw new InvalidOperationException("The click point no longer hit its owned fixture window.");
        RequireOwned(target);
        nint position = (ushort)local.X | ((nint)(ushort)local.Y << 16);
        // Route only to a verified fixture HWND. Neither the system cursor nor another process receives input.
        SendMessage(target, MouseMove, 0, position);
        SendMessage(target, LeftDown, 1, position);
        SendMessage(target, LeftUp, 0, position);
        return local;
    }

    internal void VerifyCaptionHit()
    {
        const uint hitTest = 0x0084;
        const int caption = 2;
        (Point origin, Rect bounds) = Geometry();
        Point zero = SamplePoint(bounds, 0), occupied = SamplePoint(bounds, 1);
        Point screen = new(origin.X + occupied.X, origin.Y + occupied.Y);
        if (WindowFromPhysicalPoint(new(origin.X + zero.X, origin.Y + zero.Y)) != backdrop || WindowFromPhysicalPoint(screen) != frame)
            throw new InvalidOperationException("The drag mode points no longer hit their owned windows.");
        RequireOwned(frame);
        nint position = (ushort)screen.X | ((nint)(ushort)screen.Y << 16);
        if (SendMessage(frame, hitTest, 0, position) != caption)
            throw new InvalidOperationException("An occupied mask point did not report native caption hit testing.");
    }

    internal void Wheel(int sample)
    {
        (Point origin, Rect bounds) = Geometry();
        Point local = SamplePoint(bounds, sample);
        Point screen = new(origin.X + local.X, origin.Y + local.Y);
        nint expected = sample == 0 ? backdrop : frame;
        if (WindowFromPhysicalPoint(screen) != expected)
            throw new InvalidOperationException("The wheel point no longer hit its owned fixture window.");
        RequireOwned(frame);
        // A focused window can receive wheel messages at a point outside its hit region.
        const uint wheelDown = (uint)unchecked((ushort)-120) << 16;
        nint position = (ushort)screen.X | ((nint)(ushort)screen.Y << 16);
        SendMessage(frame, MouseWheel, wheelDown, position);
    }

    private (Point, Rect) Geometry()
    {
        Point origin = default;
        if (!GetClientRect(frame, out Rect bounds) || !ClientToScreen(frame, ref origin) || bounds.Right < 120 || bounds.Bottom < 80)
            throw new InvalidOperationException("The WebView2 client rectangle was unavailable.");
        return (origin, bounds);
    }

    private static Point SamplePoint(Rect bounds, int index) =>
        new(bounds.Right * (2 * (index % 3) + 1) / 6, bounds.Bottom * (2 * (index / 3) + 1) / 4);

    private string Role(nint window)
    {
        if (window == 0) return "no window";
        if (window == frame) return "masked window";
        if (window == backdrop) return "blue backdrop";
        return GetWindowThreadProcessId(window, out uint pid) != 0 && pid == (uint)Environment.ProcessId ? "another fixture window" : "external window";
    }

    private string Describe(nint window)
    {
        if (window == 0) return "no window";
        nint root = GetAncestor(window, 2);
        if (root == 0) root = window;
        string cloak = DwmGetWindowAttribute(root, 14, out int flags, sizeof(int)) == 0 ? $"0x{flags:X}" : "unavailable";
        string owner = Role(GetWindow(root, 4));
        bool topmost = (GetWindowLong(root, -20) & 8) != 0;
        return $"{Role(window)} [child={window != root}, root={Role(root)}, owner={owner}, " +
            $"visible={IsWindowVisible(window)}, enabled={IsWindowEnabled(window)}, cloaked={cloak}, topmost={topmost}]";
    }

    private static void RequireOwned(nint window)
    {
        if (window == 0 || GetWindowThreadProcessId(window, out uint pid) == 0 || pid != (uint)Environment.ProcessId)
            throw new InvalidOperationException("An expected fixture HWND did not belong to this process.");
    }

    private nint OnMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        if (message == LeftUp) BackdropClicks++;
        return DefWindowProc(window, message, wParam, lParam);
    }

    private static bool Near(uint actual, uint expected) => NearChannel(actual, expected) &&
        NearChannel(actual >> 8, expected >> 8) && NearChannel(actual >> 16, expected >> 16);

    private static bool NearChannel(uint actual, uint expected) => Math.Abs((int)(actual & 255) - (int)(expected & 255)) <= 5;

    private static uint ReadPixel(Point screenPoint)
    {
        nint screen = GetDC(0), target = 0, bitmap = 0, previous = 0;
        if (screen == 0) throw new InvalidOperationException("Could not sample owned desktop pixels.");
        try
        {
            target = CreateCompatibleDC(screen);
            bitmap = CreateCompatibleBitmap(screen, 1, 1);
            if (target == 0 || bitmap == 0 || (previous = SelectObject(target, bitmap)) is 0 or -1 ||
                !BitBlt(target, 0, 0, 1, 1, screen, screenPoint.X, screenPoint.Y, 0x40cc0020))
                throw new InvalidOperationException("Could not copy one owned fixture pixel.");
            uint pixel = GetPixel(target, 0, 0);
            if (pixel == uint.MaxValue) throw new InvalidOperationException("Could not read the owned fixture pixel.");
            return pixel;
        }
        finally
        {
            if (previous is not (0 or -1)) SelectObject(target, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (target != 0) DeleteDC(target);
            ReleaseDC(0, screen);
        }
    }

    public void Dispose()
    {
        if (backdrop != 0) DestroyWindow(backdrop);
        backdrop = 0;
        // Windows releases the class brush when the class is unregistered.
        UnregisterClass(className, instance);
        GC.KeepAlive(windowProc);
    }

    [StructLayout(LayoutKind.Sequential)] internal record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Rect
    {
        public int Left, Top, Right, Bottom;
        public override string ToString() => $"({Left},{Top})-({Right},{Bottom})";
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
    {
        public uint Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? Menu, Name;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint WindowProc(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string type, string title);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("kernel32", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(in WindowClass type);
    [DllImport("user32", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string type, nint instance);
    [DllImport("user32", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint style, string type, string title,
        uint flags, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32", EntryPoint = "DefWindowProcW")] private static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32")] private static extern bool UpdateWindow(nint window);
    [DllImport("user32")] private static extern bool InvalidateRect(nint window, nint rect, bool erase);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, int flags);
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out Rect bounds);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Rect bounds);
    [DllImport("user32")] private static extern int GetWindowRgn(nint window, nint region);
    [DllImport("user32")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32")] private static extern nint WindowFromPhysicalPoint(Point point);
    [DllImport("user32")] private static extern nint GetAncestor(nint window, uint relation);
    [DllImport("user32")] private static extern nint GetWindow(nint window, uint relation);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32", EntryPoint = "SystemParametersInfoW")] private static extern bool SystemParametersInfo(uint action, uint parameter, out Rect value, uint flags);
    [DllImport("user32")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, uint size);
    [DllImport("user32")] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32")] private static extern bool SetRectRgn(nint region, int left, int top, int right, int bottom);
    [DllImport("gdi32")] private static extern int CombineRgn(nint destination, nint first, nint second, int mode);
    [DllImport("gdi32")] private static extern bool EqualRgn(nint first, nint second);
    [DllImport("gdi32")] private static extern int GetRgnBox(nint region, out Rect bounds);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint item);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint item);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("gdi32")] private static extern bool BitBlt(nint destination, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);
}
'@
$output = "$probe/output"
dotnet publish $project -c Release -r $rid --self-contained true -o $output --artifacts-path "$probe/build" `
    -p:UseSharedCompilation=false --disable-build-servers -v:q
if ($BuildOnly) { return $output }
Copy-Item -LiteralPath $native -Destination $output
$options = @($rid, "$probe/startup.png", "$probe/replacement.png", "$probe/invalid.png")
if ($DynamicFirst) { $options += '--dynamic-first' }
if ($InPrivate) { $options += '--inprivate' }
if ($DragMode) { $options += '--drag-mode' }
Invoke-SharpiteSmoke "$output/WindowMaskProbe.exe" $options -TimeoutSeconds 50 `
    -Environment @{ WEBVIEW2_USER_DATA_FOLDER = "$probe/profile"; WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--disable-background-networking --disable-component-update' }
