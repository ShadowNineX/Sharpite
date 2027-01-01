#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $WithLocalProfile,
    [string] $NativeDirectory,
    [string] $ArtifactsPath,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
if (!$IsWindows) { throw 'The DWM palette fixture requires Windows.' }
if (!$BuildOnly) {
    if (!$WithLocalProfile -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
        throw 'Run this fixture on a disposable hosted desktop or pass -WithLocalProfile to test only its own windows.'
    }
    if ([Environment]::OSVersion.Version.Build -lt 22000) {
        Write-Output 'SKIP: the native Windows frame palette requires Windows 11 build 22000'
        return
    }
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$artifacts = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { Join-Path $root 'artifacts' }
$probe = Join-Path $artifacts "frame-palette-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/FramePaletteProbe.csproj"
$projectXml = Get-Content -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root))
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Native frame palette probe</title>'
Set-Content "$probe/Program.cs" ((@'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

bool hosted = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";
if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !hosted && !args.Contains("--local-profile"))
    throw new PlatformNotSupportedException("The DWM palette fixture requires a hosted Windows 11 desktop or an isolated local profile.");
if (args.FirstOrDefault() != RuntimeInformation.RuntimeIdentifier)
    throw new PlatformNotSupportedException($"Expected {args.FirstOrDefault()} but got {RuntimeInformation.RuntimeIdentifier}.");

const string primaryTitle = "Palette host PROBE_ID", peerTitle = "Palette peer PROBE_ID";
var startup = new WindowsFrameColors(new(25, 82, 133), new(235, 239, 247), new(51, 101, 151));
var lightActive = new WindowsFrameColors(new(47, 105, 163), new(247, 241, 238), new(89, 127, 165));
var lightInactive = new WindowsFrameColors(new(72, 81, 103), new(226, 228, 230), new(65, 77, 89));
var darkActive = new WindowsFrameColors(new(14, 33, 54), new(233, 241, 248), new(38, 59, 80));
var darkInactive = new WindowsFrameColors(new(16, 29, 42), new(203, 216, 229), new(32, 45, 58));
var palette = new WindowsFramePalette(lightActive, lightInactive, darkActive, darkInactive);
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.palette.PROBE_ID", "Native frame palette probe")
    .UseBackend(WebViewBackend.System)
    .MainWindow(w => w.Title(primaryTitle).TitleBarTheme(TitleBarTheme.Light)
        .UseWindowsFrameColors(new(LightActive: startup, LightInactive: startup)))
    .Window("peer", w => w.Title(peerTitle))
    .Build();
Environment.ExitCode = 1;
using var stop = new CancellationTokenSource();
using var smoke = new SmokeTest(TimeProvider.System, 35, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: native Windows DWM accepted caption, text and border color updates and reset");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var primary = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
var peer = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
app.WindowReady += window => (window.Name == "main" ? primary : peer).TrySetResult(window);
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("two owned DWM frames");
var verify = Verify();
try { app.Run(); }
finally
{
    stop.Cancel();
    verify.GetAwaiter().GetResult();
}

async Task Verify()
{
    try
    {
        await Task.WhenAll(primary.Task, peer.Task).WaitAsync(stop.Token);
        Window window = await primary.Task;
        var frames = await OnUi(() => (NativeProbe.OwnedFrame(primaryTitle), NativeProbe.OwnedFrame(peerTitle)));
        var startupColors = await OnUi(() => NativeProbe.Read(frames.Item1));
        bool highContrast = await OnUi(NativeProbe.IsHighContrast);
        bool readback = startupColors.Result == 0 && !highContrast;
        if (readback) VerifyColors(startupColors.Colors, startup, "startup");
        else if (startupColors.Result != 0)
            Console.WriteLine($"SKIP: DWM color attribute readback returned HRESULT 0x{startupColors.Result:X8}");
        else
        {
            if (startupColors.Colors == Expected(startup))
                throw new InvalidOperationException("The startup colors overrode the system high-contrast frame.");
            Console.WriteLine("SKIP: system high contrast is active, so custom palette readback is unavailable");
        }
        bool captionCapture = !readback && !highContrast &&
            await OnUi(() => NativeProbe.CaptureCaptionColors(frames.Item1, startup));
        if (captionCapture)
            Console.WriteLine("PASS: owned-window pixels matched the startup caption and text colors");
        var peerBefore = readback ? await ReadActivePeer() : null;

        smoke.WaitingFor("applying caption, text and border colors");
        if (!await window.SetWindowsFrameColorsAsync(palette))
            throw new InvalidOperationException("The runtime palette updates did not receive successful DWM results.");
        bool activated = (readback || captionCapture) && await CheckPair(lightActive, lightInactive);
        await window.SetTitleBarThemeAsync(TitleBarTheme.Dark);
        if (readback)
        {
            activated = await CheckPair(darkActive, darkInactive) && activated;
            if (activated) Console.WriteLine("PASS: DWM attribute readback matched all four owned frame appearance states");
            else Console.WriteLine("SKIP: the desktop did not activate both owned frames for full DWM palette readback");
            var peerAfter = await ReadActivePeer();
            if (peerBefore is null || peerAfter is null)
                Console.WriteLine("SKIP: the desktop did not activate the peer for the isolation check");
            else if (peerBefore != peerAfter)
                throw new InvalidOperationException($"The palette changed the active peer from {peerBefore} to {peerAfter}.");
            else
                Console.WriteLine("PASS: the unconfigured peer retained its native frame colors");
        }
        else if (captionCapture)
        {
            activated = await CheckPair(darkActive, darkInactive) && activated;
            Console.WriteLine(activated
                ? "PASS: owned-window pixels matched caption and text in all four appearance states"
                : "SKIP: the desktop did not activate both windows for the full color capture");
        }

        smoke.WaitingFor("temporarily removing and restoring native decorations");
        await OnUi(() => { window.SetDecorations(false); return true; });
        if ((await window.GetStateAsync()).IsDecorated != false || await window.SetWindowsFrameColorsAsync(null))
            throw new InvalidOperationException("The borderless frame accepted a native caption palette reset.");
        await OnUi(() => { window.SetDecorations(true); return true; });
        if ((await window.GetStateAsync()).IsDecorated != true)
            throw new InvalidOperationException("The ordinary native frame was not restored.");
        if (readback || captionCapture)
            await CheckPair(darkActive, darkInactive);

        smoke.WaitingFor("resetting the native palette to system defaults");
        if (!await window.SetWindowsFrameColorsAsync(null))
            throw new InvalidOperationException("DWM did not accept the explicit reset for every color attribute.");
        if (readback)
        {
            bool resetRead = await OnUi(() =>
            {
                if (!NativeProbe.TryActivate(frames.Item1)) return false;
                var actual = ReadColors(frames.Item1);
                // Compare native defaults on this frame with the same activation and theme.
                // DWM may report resolved colors in place of its default input values.
                NativeProbe.WriteDefaults(frames.Item1);
                var expected = ReadColors(frames.Item1);
                if (actual != expected)
                    throw new InvalidOperationException($"Reset returned {actual}, expected native defaults {expected}.");
                return true;
            });
            Console.WriteLine(resetRead
                ? "PASS: the reset frame matched explicitly restored native defaults"
                : "SKIP: the desktop did not activate the reset frame for DWM readback");
        }
        smoke.Pass();

        Task<(uint Caption, uint Text, uint Border)?> ReadActivePeer() =>
            OnUi<(uint Caption, uint Text, uint Border)?>(() =>
                NativeProbe.TryActivate(frames.Item2) ? ReadColors(frames.Item2) : null);

        async Task<bool> CheckPair(WindowsFrameColors active, WindowsFrameColors inactive)
        {
            bool activeSeen = await CheckActivation(frames.Item1, active);
            bool inactiveSeen = await CheckActivation(frames.Item2, inactive);
            return activeSeen && inactiveSeen;
        }

        Task<bool> CheckActivation(nint target, WindowsFrameColors expected) => OnUi(() =>
        {
            // Both HWNDs belong to this probe. SetActiveWindow does not raise a background process.
            if (!NativeProbe.TryActivate(target)) return false;
            string state = target == frames.Item1 ? "active frame" : "inactive frame";
            if (readback)
                VerifyColors(ReadColors(frames.Item1), expected, state);
            else if (!NativeProbe.CaptureCaptionColors(frames.Item1, expected))
                throw new InvalidOperationException($"Owned-window capture did not show the expected {state} caption and text colors.");
            return true;
        });
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    catch (Exception exception) { smoke.Fail(exception.Message); }
}

static (uint Caption, uint Text, uint Border) ReadColors(nint frame)
{
    var (result, colors) = NativeProbe.Read(frame);
    if (result != 0) throw new InvalidOperationException($"DWM readback unexpectedly failed with HRESULT 0x{result:X8}.");
    return colors;
}

static void VerifyColors((uint Caption, uint Text, uint Border) actual, WindowsFrameColors expected, string state)
{
    if (actual != Expected(expected)) throw new InvalidOperationException($"{state} returned {actual}, expected {Expected(expected)}.");
}

static (uint Caption, uint Text, uint Border) Expected(WindowsFrameColors colors)
{
    static uint Color(WindowsFrameColor? color) =>
        color is { } c ? c.Red | (uint)c.Green << 8 | (uint)c.Blue << 16 : uint.MaxValue;
    return (Color(colors.Caption), Color(colors.Text), Color(colors.Border));
}

Task<T> OnUi<T>(Func<T> callback)
{
    var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    app.Dispatch(() =>
    {
        try { result.TrySetResult(callback()); }
        catch (Exception exception) { result.TrySetException(exception); }
    });
    return result.Task.WaitAsync(stop.Token);
}

internal static class NativeProbe
{
    private const uint BorderColor = 34, CaptionColor = 35, TextColor = 36;

    internal static nint OwnedFrame(string title)
    {
        nint frame = FindWindow("SharpiteWindow", title);
        if (!IsOwned(frame)) throw new InvalidOperationException("The probe did not find its own native frame.");
        return frame;
    }

    internal static bool TryActivate(nint frame)
    {
        if (!IsOwned(frame)) throw new InvalidOperationException("The probe can only activate its own fixture HWND.");
        SetActiveWindow(frame);
        return GetActiveWindow() == frame;
    }

    internal static (int Result, (uint Caption, uint Text, uint Border) Colors) Read(nint frame)
    {
        if (!IsOwned(frame)) throw new InvalidOperationException("The probe can only inspect its own fixture HWND.");
        int result = DwmGetWindowAttribute(frame, CaptionColor, out uint caption, sizeof(uint));
        if (result != 0) return (result, default);
        result = DwmGetWindowAttribute(frame, TextColor, out uint text, sizeof(uint));
        if (result != 0) return (result, default);
        result = DwmGetWindowAttribute(frame, BorderColor, out uint border, sizeof(uint));
        return (result, (caption, text, border));
    }

    internal static void WriteDefaults(nint frame)
    {
        if (!IsOwned(frame)) throw new InvalidOperationException("The probe can only reset its own fixture HWND.");
        uint systemDefault = uint.MaxValue;
        foreach (uint attribute in new[] { CaptionColor, TextColor, BorderColor })
        {
            int result = DwmSetWindowAttribute(frame, attribute, in systemDefault, sizeof(uint));
            if (result != 0)
                throw new InvalidOperationException($"Native default for attribute {attribute} returned HRESULT 0x{result:X8}.");
        }
    }

    internal static bool IsHighContrast()
    {
        HighContrast setting = new() { Size = (uint)Marshal.SizeOf<HighContrast>() };
        return SystemParametersInfo(0x0042, setting.Size, ref setting, 0) && (setting.Flags & 1) != 0;
    }

    internal static bool CaptureCaptionColors(nint frame, WindowsFrameColors expected)
    {
        if (!IsOwned(frame)) throw new InvalidOperationException("The probe can only capture its own fixture HWND.");
        Point clientOrigin = default;
        if (!GetWindowRect(frame, out Rect bounds) || !ClientToScreen(frame, ref clientOrigin)) return false;
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        int captionHeight = clientOrigin.Y - bounds.Top;
        if (width is <= 0 or > 4096 || height is <= 0 or > 4096 || captionHeight <= 0 || captionHeight >= height)
            return false;
        var bitmap = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        nint dc = CreateCompatibleDC(0), image = 0, previous = 0;
        if (dc == 0) return false;
        try
        {
            image = CreateDIBSection(dc, ref bitmap, 0, out nint pixels, 0, 0);
            if (image == 0 || pixels == 0) return false;
            previous = SelectObject(dc, image);
            // PW_RENDERFULLCONTENT includes the compositor-drawn caption on Windows 11.
            if (previous == 0 || previous == -1 || !PrintWindow(frame, dc, 2) || !GdiFlush()) return false;
            byte[] caption = new byte[width * captionHeight * 4];
            Marshal.Copy(pixels, caption, 0, caption.Length);
            int fill = 0, text = 0;
            for (int i = 0; i < caption.Length; i += 4)
            {
                var color = new WindowsFrameColor(caption[i + 2], caption[i + 1], caption[i]);
                if (color == expected.Caption) fill++;
                if (color == expected.Text) text++;
            }
            return fill >= width && text >= 10;
        }
        finally
        {
            if (previous != 0 && previous != -1) SelectObject(dc, previous);
            if (image != 0) DeleteObject(image);
            DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ImportantColors, FirstPaletteEntry;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast
    {
        public uint Size, Flags;
        public nint Scheme;
    }

    private static bool IsOwned(nint window) =>
        window != 0 && GetWindowThreadProcessId(window, out uint process) == GetCurrentThreadId() &&
        process == (uint)Environment.ProcessId;

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string windowClass, string title);
    [DllImport("user32.dll")] private static extern nint SetActiveWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetActiveWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect bounds);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint window, nint dc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint colors,
        out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint size, ref HighContrast setting, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out uint value, uint size);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, uint attribute, in uint value, uint size);
}
'@).Replace('PROBE_ID', $id))

$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
    [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
$output = "$probe/output"
if ($RuntimeIdentifier) {
    dotnet publish $project -c Release -r $rid --self-contained true -o $output `
        --artifacts-path "$probe/build" -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers -m:1 -v:q
} else {
    dotnet build $project -c Release -o $output `
        --artifacts-path "$probe/build" -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers -m:1 -v:q
}
$exe = "$output/FramePaletteProbe.exe"
if ($BuildOnly) { $exe; return }
if ($NativeDirectory) {
    Copy-Item -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll') -Destination $output
}
$profile = Join-Path $probe 'profile'
New-Item -ItemType Directory -Path $profile | Out-Null
$flags = @($rid; if ($WithLocalProfile) { '--local-profile' })
Invoke-SharpiteSmoke $exe $flags -TimeoutSeconds 60 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = $profile }
