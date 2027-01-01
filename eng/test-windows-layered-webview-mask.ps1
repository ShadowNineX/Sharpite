#Requires -Version 7.3
param([switch] $WithLocalProfile, [string] $NativeDirectory, [string] $ArtifactsPath = $env:CODEX_BUILD_OUT)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'The layered webview mask fixture requires Windows and WebView2.' }
if (!$WithLocalProfile -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Pass -WithLocalProfile to test only the fixture windows on this desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if (!$NativeDirectory) { $NativeDirectory = Join-Path $root "artifacts/native/$rid" }
$native = (Resolve-Path -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll')).Path
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root 'artifacts' }
$probe = Join-Path $ArtifactsPath "layered-webview-mask-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/profile" | Out-Null
$project = "$probe/LayeredWebViewMaskProbe.csproj"
$projectXml = Get-Content -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root))
Set-Content -LiteralPath "$probe/frontend/index.html" @'
<!doctype html>
<meta charset="utf-8">
<title>Owned mask probe</title>
<style>html { background: #00ff00; }</style>
<script>
let tick = 0;
setInterval(() => { document.title = 'Mask heartbeat ' + ++tick; }, 250);
</script>
'@
Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

string id = Guid.NewGuid().ToString("N");
string title = "Layered webview mask " + id;
using var app = SharpiteApp.CreateBuilder().Identity("org.sharpite.probe.layeredmask." + id, "Layered mask probe")
    .UseBackend(WebViewBackend.System)
    .MainWindow(w => w.Title(title).Size(300, 150).Borderless(true))
    .Build();
Environment.ExitCode = 1;
int heartbeats = 0;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: verified the owned native alpha control, WebView2 behavior and restoration");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
app.WindowReady += _ => ready.TrySetResult();
app.DocumentTitleChanged += (_, text) =>
{
    if (text.StartsWith("Mask heartbeat ", StringComparison.Ordinal)) Interlocked.Increment(ref heartbeats);
};
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
_ = Verify();
app.Run();

async Task Verify()
{
    try
    {
        await ready.Task;
        smoke.Begin("the owned native and browser pixel controls");
        MaskScene scene = await OnUi(() => new MaskScene(title));
        try
        {
            uint[] normal = [0x00ff00, 0x00ff00, 0x00ff00];
            uint[] mask = [0, 0x000080, 0x0000ff];
            await WaitFor(() => scene.ReadPixels(), pixels => Matches(pixels, mask), "native PNG blend");
            string controlHits = await OnUi(scene.Hits);
            if (controlHits != "backdrop/control/control")
                throw new InvalidOperationException($"Unexpected native alpha-control hits: {controlHits}.");
            await OnUi(() => { scene.ShowBrowser(); return true; });
            await WaitFor(() => scene.ReadPixels(), pixels => Matches(pixels, normal), "ordinary green WebView2 pixels");
            int before = Volatile.Read(ref heartbeats);
            await OnUi(() => { scene.LayerBrowser(); return true; });
            await WaitFor(() => Volatile.Read(ref heartbeats), count => count > before, "the layered browser heartbeat");
            uint[] layered = await OnUi(scene.ReadPixels);
            string browserHits = await OnUi(scene.Hits);
            Console.WriteLine($"OBSERVED: layered WebView2 pixels (COLORREF) {string.Join("/", layered.Select(value => value.ToString("X6")))}; hits={browserHits}");
            if (Matches(layered, mask))
            {
                if (browserHits != "backdrop/browser/browser")
                    throw new InvalidOperationException("The layered browser had unexpected transparent-point hit routing.");
                Console.WriteLine("OBSERVED: the PNG surface replaced the visible WebView2 pixels while its document kept running");
            }
            else if (Matches(layered, normal))
                Console.WriteLine("OBSERVED: the live child WebView2 painted over the PNG surface");
            else
                Console.WriteLine("OBSERVED: the layered HWND used a different composition result; inspect the sampled pixels");
            await OnUi(() => { scene.RestoreBrowser(); return true; });
            await WaitFor(() => scene.ReadPixels(), pixels => Matches(pixels, normal), "restored green WebView2 pixels");
        }
        finally { await OnUi(() => { scene.Dispose(); return true; }); }
        smoke.Pass();
    }
    catch (Exception exception) { smoke.Fail(exception.Message); }
}

async Task WaitFor<T>(Func<T> read, Predicate<T> expected, string description)
{
    for (int attempt = 0; attempt < 75; attempt++)
    {
        if (expected(await OnUi(read))) return;
        await Task.Delay(60);
    }
    throw new InvalidOperationException($"Timed out waiting for {description}.");
}

Task<T> OnUi<T>(Func<T> read)
{
    var completed = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    app.Dispatch(() =>
    {
        try { completed.TrySetResult(read()); }
        catch (Exception exception) { completed.TrySetException(exception); }
    });
    return completed.Task;
}

static bool Matches(uint[] actual, uint[] expected) => actual.Zip(expected).All(pair =>
    MatchChannel(pair.First, pair.Second, 0) && MatchChannel(pair.First, pair.Second, 8) &&
    MatchChannel(pair.First, pair.Second, 16));

static bool MatchChannel(uint actual, uint expected, int shift) =>
    Math.Abs((int)((actual >> shift) & 255) - (int)((expected >> shift) & 255)) <= 4;

internal sealed class MaskScene : IDisposable
{
    private const int Layered = 0x00080000, NoActivate = 0x0010, Show = 0x0040;
    private static readonly int[] Columns = [50, 150, 250];
    private readonly nint browser, backdrop;
    private nint control;
    private readonly Native.Rect original;
    private readonly int originalStyle;
    private readonly string popupClass = "SharpiteMaskProbe" + Guid.NewGuid().ToString("N");
    private readonly nint module = Native.GetModuleHandle(null);
    private readonly MaskBitmap bitmap = new();
    private bool changedStyle;

    internal MaskScene(string title)
    {
        browser = Native.FindWindow("SharpiteWindow", title);
        if (!Native.Owns(browser) || !Native.GetWindowRect(browser, out original))
            throw new InvalidOperationException("The probe found no owned browser HWND.");
        originalStyle = Native.GetWindowLong(browser, -20);
        if ((originalStyle & Layered) != 0) throw new InvalidOperationException("The browser already has a layered style.");
        try
        {
            var type = new Native.WindowClass
            {
                Proc = Marshal.GetFunctionPointerForDelegate(Native.Dispatch),
                Instance = module,
                Brush = Native.GetStockObject(4),
                Name = popupClass,
            };
            if (Native.RegisterClass(ref type) == 0) throw new InvalidOperationException("Could not register the owned window class.");
            backdrop = MakePopup("Owned mask backdrop", 0x08000080);
            control = MakePopup("Owned native mask control", 0x08000080 | Layered);
            if (!Native.SetWindowPos(browser, 0, 0, 0, 0, 0, NoActivate | 0x0003))
                throw new InvalidOperationException("Could not move the browser behind its controls.");
            ShowPopup(backdrop);
            UpdateMask(control, bitmap);
            ShowPopup(control);
        }
        catch { Dispose(); throw; }
    }

    internal void ShowBrowser()
    {
        if (!Native.DestroyWindow(control)) throw new InvalidOperationException("Could not close the native positive control.");
        control = 0;
        ShowPopup(browser);
    }

    internal void LayerBrowser()
    {
        Native.SetWindowLong(browser, -20, Native.GetWindowLong(browser, -20) | Layered);
        changedStyle = true;
        if ((Native.GetWindowLong(browser, -20) & Layered) == 0)
            throw new InvalidOperationException("The browser refused the layered style.");
        UpdateMask(browser, bitmap);
    }

    internal void RestoreBrowser()
    {
        if (!changedStyle) return;
        Native.SetWindowLong(browser, -20, Native.GetWindowLong(browser, -20) & ~Layered);
        changedStyle = false;
        if ((Native.GetWindowLong(browser, -20) & Layered) != 0 ||
            !Native.SetWindowPos(browser, -1, 0, 0, 0, 0, NoActivate | 0x0023))
            throw new InvalidOperationException("Could not restore the browser's regular rendering.");
    }

    internal string Hits() => string.Join("/", Columns.Select(x => Hit(x) switch
    {
        nint window when window == backdrop => "backdrop",
        nint window when window == control => "control",
        nint window when window == browser => "browser",
        _ => "other",
    }));

    internal uint[] ReadPixels()
    {
        if (Columns.Any(x => !Native.Owns(Hit(x))))
            throw new InvalidOperationException($"The fixture no longer owns every screen sample point ({Hits()}).");
        using var pixel = new MaskBitmap(1, 1);
        nint screen = Native.GetDC(0);
        if (screen == 0) throw new InvalidOperationException("Could not acquire the screen DC.");
        try
        {
            return Columns.Select(x =>
            {
                if (!Native.BitBlt(pixel.Dc, 0, 0, 1, 1, screen, original.Left + x, original.Top + 75, 0x40cc0020) ||
                    !Native.GdiFlush())
                    throw new InvalidOperationException("Could not sample an owned window.");
                uint bgra = (uint)Marshal.ReadInt32(pixel.Pixels);
                return (bgra & 0x00ff00) | ((bgra & 255) << 16) | ((bgra >> 16) & 255);
            }).ToArray();
        }
        finally { Native.ReleaseDC(0, screen); }
    }

    public void Dispose()
    {
        if (Native.Owns(control)) Native.DestroyWindow(control);
        if (Native.Owns(backdrop)) Native.DestroyWindow(backdrop);
        Native.UnregisterClass(popupClass, module);
        bitmap.Dispose();
        if (!Native.Owns(browser)) return;
        Native.SetWindowLong(browser, -20, originalStyle);
        Native.SetWindowPos(browser, (originalStyle & 8) != 0 ? -1 : -2, original.Left, original.Top,
            original.Right - original.Left, original.Bottom - original.Top, NoActivate | 0x0020);
    }

    private nint MakePopup(string title, int extended)
    {
        nint window = Native.CreateWindowEx(extended, popupClass, title, unchecked((int)0x80000000),
            original.Left, original.Top, 300, 150, 0, 0, module, 0);
        if (!Native.Owns(window)) throw new InvalidOperationException("Could not create an owned mask control.");
        return window;
    }

    private void ShowPopup(nint window)
    {
        if (!Native.SetWindowPos(window, -1, original.Left, original.Top, 300, 150, NoActivate | Show))
            throw new InvalidOperationException("Could not show an owned mask control.");
    }

    private nint Hit(int x) => Native.GetAncestor(Native.WindowFromPhysicalPoint(new(original.Left + x, original.Top + 75)), 2);

    private void UpdateMask(nint window, MaskBitmap bitmap)
    {
        var target = new Native.Point(original.Left, original.Top);
        var size = new Native.Point(300, 150);
        var source = new Native.Point(0, 0);
        var blend = new Native.Blend { Alpha = 255, Format = 1 };
        if (!Native.UpdateLayeredWindow(window, 0, ref target, ref size, bitmap.Dc, ref source, 0, ref blend, 2))
            throw new InvalidOperationException($"Windows refused the layered PNG: {Marshal.GetLastPInvokeError()}.");
    }
}

internal sealed class MaskBitmap : IDisposable
{
    private readonly nint bitmap, previous;
    internal nint Dc { get; }
    internal nint Pixels { get; }

    internal MaskBitmap() : this(300, 150)
    {
        // Three original red RGBA pixels at alpha 0, 128 and 255.
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAMAAAABCAYAAAAb4BS0AAAAEklEQVR42mP4z8DAAMQNQPwfABt0BH35Aab4AAAAAElFTkSuQmCC";
        var mask = DesktopImage.DecodePng(Convert.FromBase64String(png)).Rgba.Span;
        var pixels = new byte[300 * 150 * 4];
        for (int index = 0; index < pixels.Length; index += 4)
        {
            int source = index / 4 % 300 / 100 * 4;
            byte alpha = mask[source + 3];
            pixels[index + 2] = (byte)(mask[source] * alpha / 255);
            pixels[index + 3] = alpha;
        }
        Marshal.Copy(pixels, 0, Pixels, pixels.Length);
    }

    internal MaskBitmap(int width, int height)
    {
        Dc = Native.CreateCompatibleDC(0);
        if (Dc == 0) throw new InvalidOperationException("Could not allocate a bitmap DC.");
        try
        {
            var info = new Native.BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
            bitmap = Native.CreateDIBSection(Dc, ref info, 0, out nint pixels, 0, 0);
            if (bitmap == 0) throw new InvalidOperationException("Could not allocate a DIB.");
            Pixels = pixels;
            previous = Native.SelectObject(Dc, bitmap);
            if (previous == 0 || previous == -1) throw new InvalidOperationException("Could not select the DIB.");
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (previous != 0 && previous != -1) Native.SelectObject(Dc, previous);
        if (bitmap != 0) Native.DeleteObject(bitmap);
        if (Dc != 0) Native.DeleteDC(Dc);
    }
}

internal static class Native
{
    internal delegate nint WindowProc(nint window, uint message, nuint wp, nint lp);
    internal static readonly WindowProc Dispatch = DefWindowProc;
    internal static bool Owns(nint window) =>
        window != 0 && GetWindowThreadProcessId(window, out uint pid) != 0 && pid == (uint)Environment.ProcessId;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct WindowClass
    {
        public uint Style;
        public nint Proc;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Brush;
        public string? Menu, Name;
    }

    [StructLayout(LayoutKind.Sequential)] internal readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] internal struct Blend { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] internal struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ImportantColors;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    internal static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    internal static extern nint DefWindowProc(nint window, uint message, nuint wp, nint lp);
    [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode)]
    internal static extern ushort RegisterClass(ref WindowClass type);
    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)]
    internal static extern bool UnregisterClass(string name, nint module);
    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    internal static extern nint FindWindow(string type, string title);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    internal static extern nint CreateWindowEx(int exStyle, string type, string title, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] internal static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, int flags);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint window, out Rect bounds);
    [DllImport("user32.dll")] internal static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] internal static extern nint GetAncestor(nint window, int flags);
    [DllImport("user32.dll")] internal static extern nint WindowFromPhysicalPoint(Point point);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] internal static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] internal static extern int SetWindowLong(nint window, int index, int style);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool UpdateLayeredWindow(nint window, nint target, ref Point destination, ref Point size,
        nint source, ref Point origin, uint key, ref Blend blend, uint flags);
    [DllImport("user32.dll")] internal static extern nint GetDC(nint window);
    [DllImport("user32.dll")] internal static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] internal static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] internal static extern nint GetStockObject(int index);
    [DllImport("gdi32.dll")] internal static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint colors, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] internal static extern nint SelectObject(nint dc, nint item);
    [DllImport("gdi32.dll")] internal static extern bool DeleteObject(nint item);
    [DllImport("gdi32.dll")] internal static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] internal static extern bool GdiFlush();
    [DllImport("gdi32.dll")] internal static extern bool BitBlt(nint dest, int x, int y, int w, int h, nint source, int sx, int sy, uint operation);
}
'@
$output = "$probe/output"
dotnet build $project -c Release -o $output --artifacts-path "$probe/build" -p:UseSharedCompilation=false --disable-build-servers -v:q
Copy-Item -LiteralPath $native -Destination $output
Invoke-SharpiteSmoke "$output/LayeredWebViewMaskProbe.exe" @() -TimeoutSeconds 45 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = "$probe/profile" }
