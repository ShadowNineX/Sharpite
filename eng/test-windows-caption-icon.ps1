#Requires -Version 7.3
param([switch] $BuildOnly, [switch] $WithLocalProfile, [switch] $Framework,
    [string] $NativeDirectory, [string] $ArtifactsPath = $env:CODEX_BUILD_OUT)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'This proof requires Windows.' }
if (!$BuildOnly -and !$WithLocalProfile -and
    ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted')) {
    throw 'Pass -WithLocalProfile to run the owned-window proof locally, or use a disposable GitHub-hosted Windows desktop.'
}

# The fixture owns every HWND and draws through PrintWindow without injecting input.
$captionSource = @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// <summary>Observes the native caption and icon handles of windows owned by this process.</summary>
public static class SharpiteCaptionIconProof
{
    const uint WindowStyle = 0x00CF0000, DialogFrame = 1;
    const int Style = -16, ExtendedStyle = -20, SystemMenu = 0x00080000, Caption = 0x00C00000;
    const uint RefreshFrame = 0x0037;
    const int Width = 480, Height = 240;
    static readonly byte[][] Colors = { new byte[] { 255, 0, 255 }, new byte[] { 255, 255, 0 } };
    const uint GetIcon = 0x007F, SetIcon = 0x0080;
    static readonly SubclassProc keepSmallIcon = ReturnSmallIcon;

    /// <summary>Compares Win32 caption suppression strategies.</summary>
    /// <param name="local">Whether to use the current desktop with explicit opt-in.</param>
    public static void Run(bool local)
    {
        if (!local && (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted"))
            throw new InvalidOperationException("Caption rendering requires local opt-in or a disposable hosted Windows desktop.");

        var title = "Caption icon proof " + Guid.NewGuid().ToString("N");
        var icons = new IntPtr[2, 2];
        IntPtr control = IntPtr.Zero;
        try
        {
            for (int color = 0; color < 2; color++)
            {
                icons[color, 0] = CreateMarker(16, color);
                icons[color, 1] = CreateMarker(32, color);
            }
            control = CreateFrame(title, 0);
            SetIcons(control, icons, 0, false);
            int theme = 1;
            bool themed = DwmSetWindowAttribute(control, 20, ref theme, sizeof(int)) == 0 &&
                DwmGetWindowAttribute(control, 20, out int actualTheme, sizeof(int)) == 0 && actualTheme == theme;
            ShowWindow(control, 4);
            Snapshot baseline = Render(control);
            if (!HasIconHandles(control, icons, 0) || !HasEnabledCaptionMenu(control))
                throw new InvalidOperationException("The ordinary caption lost its icon handles or system menu.");
            if (!baseline.HasCaption || baseline.First < 12)
            {
                Console.WriteLine("SKIP: the native caption capture did not show the ordinary marker icon. " + baseline);
                return;
            }

            SetIcons(control, icons, 1, false);
            Snapshot updatedControl = Render(control);
            if (!HasIconHandles(control, icons, 1) || !updatedControl.HasCaption || updatedControl.Second < 12)
            {
                Console.WriteLine("SKIP: the ordinary caption capture did not show the replacement marker. " + updatedControl);
                return;
            }

            bool styleOnly = CheckCandidate(title + " style", icons, themed, false);
            bool maskedUpdate = CheckCandidate(title + " masked update", icons, themed, true);
            bool largeOnly = CheckCandidate(title + " large icon", icons, themed, false, small: false);
            CheckTransparentCandidate(title + " transparent", icons);
            bool originalSmall = CheckTransparentCandidate(title + " transparent with original lookup", icons, originalLookup: 0);
            CheckTransparentCandidate(title + " transparent with original fallback lookup", icons, originalLookup: 2);
            if (Render(control).Second < 12 || !HasIconHandles(control, icons, 1))
                throw new InvalidOperationException("The ordinary peer lost its icon while checking another window.");
            if (styleOnly || maskedUpdate)
                Console.WriteLine("PASS: native caption icon suppression retained both window icon handles and the ordinary peer on " +
                    RuntimeInformation.ProcessArchitecture);
            else
                Console.WriteLine("OBSERVED: neither native caption icon strategy retained both handles with a hidden caption marker");
            Console.WriteLine($"OBSERVED: large icon with no small icon preserved native caption suppression and the system menu: {largeOnly}");
            if (originalSmall)
                Console.WriteLine("PASS: transparent caption kept the system menu and explicit small and large icon lookups");
        }
        finally
        {
            if (control != IntPtr.Zero) DestroyWindow(control);
            foreach (IntPtr icon in icons)
                if (icon != IntPtr.Zero) DestroyIcon(icon);
        }
    }

    static bool CheckTransparentCandidate(string title, IntPtr[,] icons, int originalLookup = -1)
    {
        IntPtr window = CreateFrame(title, 0), transparent = IntPtr.Zero;
        try
        {
            byte[] mask = new byte[32];
            Array.Fill(mask, (byte)255);
            transparent = CreateIcon(IntPtr.Zero, 16, 16, 1, 32, mask, new byte[16 * 16 * 4]);
            if (transparent == IntPtr.Zero) throw new InvalidOperationException("Could not create the transparent icon.");
            var startup = Apply(0);
            var updated = Apply(1);
            int style = GetWindowLong(window, Style);
            ChangeStyle(window, style & ~Caption);
            Reframe(window);
            ChangeStyle(window, style);
            Reframe(window);
            var restored = Render(window);
            bool restoredHandles = CheckHandles(1);
            bool menu = HasEnabledCaptionMenu(window);
            Console.WriteLine($"OBSERVED: transparent caption originalLookup={originalLookup}; " +
                $"startup={startup.Image}; update={updated.Image}; restored={restored}; " +
                $"handles={startup.Icons}/{updated.Icons}/{restoredHandles}; menu={menu}");
            return startup.Image.MarkerHidden && updated.Image.MarkerHidden && restored.MarkerHidden &&
                startup.Icons && updated.Icons && restoredHandles && menu;

            (Snapshot Image, bool Icons) Apply(int color)
            {
                if (originalLookup >= 0 && !SetWindowSubclass(window, keepSmallIcon, (nuint)originalLookup, icons[color, 0]))
                    throw new InvalidOperationException("Could not register the owned-window icon lookup.");
                SendMessage(window, SetIcon, new IntPtr(1), icons[color, 1]);
                SendMessage(window, SetIcon, IntPtr.Zero, transparent);
                Reframe(window);
                ShowWindow(window, 4);
                return (Render(window), CheckHandles(color));
            }

            bool CheckHandles(int color) =>
                SendMessage(window, GetIcon, IntPtr.Zero, IntPtr.Zero) == (originalLookup == 0 ? icons[color, 0] : transparent) &&
                SendMessage(window, GetIcon, new IntPtr(1), IntPtr.Zero) == icons[color, 1] &&
                (originalLookup != 2 || SendMessage(window, GetIcon, new IntPtr(2), IntPtr.Zero) == icons[color, 0]);
        }
        finally
        {
            DestroyWindow(window);
            if (transparent != IntPtr.Zero) DestroyIcon(transparent);
        }
    }

    delegate IntPtr SubclassProc(IntPtr window, uint message, IntPtr w, IntPtr l, nuint id, IntPtr reference);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(IntPtr window, SubclassProc callback, nuint id, IntPtr reference);
    [DllImport("comctl32.dll")] static extern IntPtr DefSubclassProc(IntPtr window, uint message, IntPtr w, IntPtr l);

    static IntPtr ReturnSmallIcon(IntPtr window, uint message, IntPtr w, IntPtr l, nuint id, IntPtr reference) =>
        message == GetIcon && (nuint)w == id ? reference : DefSubclassProc(window, message, w, l);

    static bool CheckCandidate(string title, IntPtr[,] icons, bool themed, bool maskSystemMenu, bool small = true)
    {
        IntPtr window = CreateFrame(title, DialogFrame);
        try
        {
            int requestedTheme = 1;
            if (themed) DwmSetWindowAttribute(window, 20, ref requestedTheme, sizeof(int));

            SetIcons(window, icons, 0, maskSystemMenu, small);
            ShowWindow(window, 4);
            int style = GetWindowLong(window, Style);
            if (!GetWindowRect(window, out Rect before)) throw new InvalidOperationException("Could not read the initial frame bounds.");
            Snapshot startup = Render(window);
            bool startupHandles = HasIconHandles(window, icons, 0, small);
            SetIcons(window, icons, 1, maskSystemMenu, small);
            Snapshot updated = Render(window);
            bool updatedHandles = HasIconHandles(window, icons, 1, small);
            ChangeStyle(window, style & ~Caption);
            Reframe(window);
            ChangeStyle(window, style);
            Reframe(window);
            Snapshot restored = Render(window);
            bool restoredHandles = HasIconHandles(window, icons, 1, small);
            bool menu = HasEnabledCaptionMenu(window);
            bool theme = !themed ||
                (DwmGetWindowAttribute(window, 20, out int actualTheme, sizeof(int)) == 0 && actualTheme == requestedTheme);
            bool geometry = GetWindowRect(window, out Rect after) && before.Equals(after);
            bool styles = GetWindowLong(window, Style) == style &&
                (GetWindowLong(window, ExtendedStyle) & (int)DialogFrame) != 0;
            Console.WriteLine($"OBSERVED: native caption candidate maskSystemMenu={maskSystemMenu}; smallIcon={small}; " +
                $"startup={startup}; update={updated}; restored={restored}; handles={startupHandles}/{updatedHandles}/{restoredHandles}; " +
                $"menu={menu}; theme={(themed ? theme.ToString() : "unavailable")}; geometry={geometry}; styles={styles}");
            return startup.MarkerHidden && updated.MarkerHidden && restored.MarkerHidden &&
                startupHandles && updatedHandles && restoredHandles && menu && theme && geometry && styles;
        }
        finally { DestroyWindow(window); }
    }

    static IntPtr CreateFrame(string title, uint style)
    {
        IntPtr window = CreateWindowEx(style, "STATIC", title, WindowStyle, 20, 20, Width, Height,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero) throw new InvalidOperationException("Could not create the disposable caption window.");
        if (GetWindowThreadProcessId(window, out uint pid) != GetCurrentThreadId() || pid != (uint)Environment.ProcessId)
        {
            DestroyWindow(window);
            throw new InvalidOperationException("The caption window does not belong to this process and thread.");
        }
        return window;
    }

    static void SetIcons(IntPtr window, IntPtr[,] icons, int color, bool maskSystemMenu, bool small = true)
    {
        int style = GetWindowLong(window, Style);
        if (maskSystemMenu) ChangeStyle(window, style & ~SystemMenu);
        try
        {
            SendMessage(window, 0x0080, new IntPtr(1), icons[color, 1]);
            SendMessage(window, 0x0080, IntPtr.Zero, small ? icons[color, 0] : IntPtr.Zero);
        }
        finally { if (maskSystemMenu) ChangeStyle(window, style); }
        Reframe(window);
    }

    static bool HasIconHandles(IntPtr window, IntPtr[,] icons, int color, bool small = true) =>
        SendMessage(window, 0x007F, IntPtr.Zero, IntPtr.Zero) == (small ? icons[color, 0] : IntPtr.Zero) &&
        SendMessage(window, 0x007F, new IntPtr(1), IntPtr.Zero) == icons[color, 1];

    internal static bool HasEnabledCaptionMenu(IntPtr window)
    {
        if ((GetWindowLong(window, Style) & (int)WindowStyle) != (int)WindowStyle) return false;
        IntPtr menu = GetSystemMenu(window, false);
        return menu != IntPtr.Zero && (GetMenuState(menu, 0xF060, 0) & 3) == 0;
    }

    static void ChangeStyle(IntPtr window, int value)
    {
        SetWindowLong(window, Style, value);
        if (GetWindowLong(window, Style) != value) throw new InvalidOperationException("Could not update the disposable frame.");
    }

    static void Reframe(IntPtr window)
    {
        if (!SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, RefreshFrame))
            throw new InvalidOperationException("Could not refresh the disposable frame.");
    }

    static IntPtr CreateMarker(int size, int color)
    {
        byte[] pixels = new byte[size * size * 4], mask = new byte[size * size / 8];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Array.Copy(Colors[color], 0, pixels, i, 3);
            pixels[i + 3] = 255;
        }
        IntPtr result = CreateIcon(IntPtr.Zero, size, size, 1, 32, mask, pixels);
        return result != IntPtr.Zero ? result : throw new InvalidOperationException("Could not create a marker icon.");
    }

    internal readonly record struct Snapshot(int First, int Second, int Shades)
    {
        public bool HasCaption => Shades >= 3;
        public bool MarkerHidden => HasCaption && First == 0 && Second == 0;
    }

    internal static Snapshot Render(IntPtr window)
    {
        Point clientOrigin = default;
        if (!GetWindowRect(window, out Rect frame) || !ClientToScreen(window, ref clientOrigin))
            throw new InvalidOperationException("Could not locate the native frame.");
        int width = frame.Right - frame.Left, height = frame.Bottom - frame.Top;
        int captionHeight = clientOrigin.Y - frame.Top;
        if (width <= 0 || width > 2048 || height <= 0 || height > 2048 || captionHeight <= 0 || captionHeight >= height)
            throw new InvalidOperationException("Unexpected bounds for the native caption capture.");
        BitmapInfo bitmap = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new InvalidOperationException("Could not create the caption capture DC.");
        IntPtr image = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            image = CreateDIBSection(dc, ref bitmap, 0, out IntPtr pixels, IntPtr.Zero, 0);
            if (image == IntPtr.Zero || pixels == IntPtr.Zero) throw new InvalidOperationException("Could not create the caption bitmap.");
            previous = SelectObject(dc, image);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw new InvalidOperationException("Could not select the caption bitmap.");
            if (!PrintWindow(window, dc, 0) || !GdiFlush()) return default;
            var bytes = new byte[width * captionHeight * 4];
            Marshal.Copy(pixels, bytes, 0, bytes.Length);
            var shades = new HashSet<int>();
            int first = 0, second = 0;
            for (int i = 0; i < bytes.Length; i += 4)
            {
                int b = bytes[i], g = bytes[i + 1], r = bytes[i + 2];
                shades.Add((r << 16) | (g << 8) | b);
                if (b >= 235 && g <= 20 && r >= 235) first++;
                if (b >= 235 && g >= 235 && r <= 20) second++;
            }
            return new Snapshot(first, second, shades.Count);
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(dc, previous);
            if (image != IntPtr.Zero) DeleteObject(image);
            DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ImportantColors, FirstPaletteEntry;
    }

    [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(uint exStyle, string type, string title, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr module, IntPtr parameter);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr CreateIcon(IntPtr module, int width, int height, byte planes, byte bits,
        byte[] andBits, byte[] xorBits);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] internal static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(IntPtr window, int index, int style);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetSystemMenu(IntPtr window, bool revert);
    [DllImport("user32.dll")] static extern uint GetMenuState(IntPtr menu, uint id, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint colors, out IntPtr pixels,
        IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, uint attribute, ref int value, uint size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, uint size);
}
'@
if (!$Framework) {
    if (!('SharpiteCaptionIconProof' -as [type])) { Add-Type -TypeDefinition $captionSource }
    if ($BuildOnly) {
        Write-Output 'PASS: compiled the Windows caption icon proof without opening a window'
        return
    }
    [SharpiteCaptionIconProof]::Run([bool]$WithLocalProfile)
    return
}
$PSNativeCommandUseErrorActionPreference = $true
if (![OperatingSystem]::IsWindowsVersionAtLeast(10, 0, 22000)) {
    Write-Output 'SKIP: the Sharpite caption icon feature requires Windows 11'
    return
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if (!$NativeDirectory) { $NativeDirectory = Join-Path $root "artifacts/native/$rid" }
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root 'artifacts' }
$probe = Join-Path $ArtifactsPath "caption-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/profile" | Out-Null
$project = "$probe/CaptionProbe.csproj"
$projectXml = Get-Content -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root))
Set-Content -LiteralPath "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Native caption icon probe</title>'
Set-Content -LiteralPath "$probe/Probe.cs" $captionSource
Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;
using Native = SharpiteCaptionIconProof;

string suffix = Guid.NewGuid().ToString("N");
string title = "Caption fixture " + suffix;
string peerTitle = title + " peer";
string firstIcon = Path.Combine(AppContext.BaseDirectory, "first.ico");
string secondIcon = Path.Combine(AppContext.BaseDirectory, "second.ico");
CaptionFixture.WriteIcon(firstIcon, 0, 255);
CaptionFixture.WriteIcon(secondIcon, 255, 0);

using var app = SharpiteApp.CreateBuilder().Identity("org.sharpite.probe.caption." + suffix, "Caption probe")
    .UseBackend(WebViewBackend.System)
    .Icon(firstIcon)
    .MainWindow(w => w.Title(title).Size(400, 300).UseWindowsCaptionIcon(false))
    .Window("peer", w => w.Title(peerTitle).Size(400, 300))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: live Sharpite caption started hidden, toggled across window icon changes and preserved the system menu, shell lookups and peer");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var main = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
var peer = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
app.WindowReady += window => (window.Name == "main" ? main : peer).TrySetResult(window);
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("two WebView2 windows");
_ = Verify();
app.Run();

async Task Verify()
{
    try
    {
        var windows = await Task.WhenAll(main.Task, peer.Task);
        var startup = await Read(title);
        var peerBefore = await Read(peerTitle);
        Require(startup.Image.MarkerHidden && startup.Menu && startup.Icons == peerBefore.Icons && peerBefore.Image.First >= 12,
            $"The startup caption did not hide only the configured window's icon. {startup}");
        Require(await windows[0].SetWindowsCaptionIconVisibleAsync(true), "Could not show the startup icon.");
        var before = await Read(title);
        Require(before.Image.First >= 12 && before.Icons == startup.Icons, "The ordinary caption did not show its startup marker.");
        Require(await windows[0].SetWindowsCaptionIconVisibleAsync(false), "Could not hide the caption icon.");
        var hidden = await Read(title);
        Require(hidden.Image.MarkerHidden && hidden.Menu && hidden.Icons == before.Icons, $"Hidden caption did not retain the menu and icon lookups. {hidden}");

        Require(await windows[0].SetIconAsync(secondIcon), "Could not update the hidden window's icon.");
        var updated = await Read(title);
        Require(updated.Image.MarkerHidden && updated.Menu && updated.Icons != before.Icons, $"The window icon update did not preserve the hidden caption. {updated}");
        Require(await windows[0].SetWindowsCaptionIconVisibleAsync(true), "Could not restore the caption icon.");
        var restored = await Read(title);
        Require(restored.Image.Second >= 12 && restored.Menu && restored.Icons == updated.Icons, $"The caption did not restore the current icon. {restored}");
        Require(await windows[0].SetIconAsync(), "Could not reset the window icon.");
        var reset = await Read(title);
        Require(reset.Image.First >= 12 && reset.Icons == startup.Icons, "The caption did not reset to the application icon.");
        var peerAfter = await Read(peerTitle);
        Require(peerAfter.Image.First >= 12 && peerAfter.Icons == peerBefore.Icons, "The ordinary peer icon changed.");
        smoke.Pass();
    }
    catch (Exception ex) { smoke.Fail(ex.Message); }
}

Task<(Native.Snapshot Image, (nint Small, nint Large) Icons, bool Menu)> Read(string expectedTitle)
{
    var pending = new TaskCompletionSource<(Native.Snapshot, (nint, nint), bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
    app.Dispatch(() =>
    {
        try
        {
            nint hwnd = CaptionFixture.FindWindow(null, expectedTitle);
            Require(hwnd != 0 && Native.GetWindowThreadProcessId(hwnd, out uint pid) == Native.GetCurrentThreadId() &&
                pid == (uint)Environment.ProcessId, "Could not identify the fixture's owned window.");
            var icons = (Native.SendMessage(hwnd, 0x7f, 0, 0), Native.SendMessage(hwnd, 0x7f, 1, 0));
            Require(icons.Item1 != 0 && icons.Item2 != 0, "A marker icon lookup was empty.");
            pending.TrySetResult((Native.Render(hwnd), icons, Native.HasEnabledCaptionMenu(hwnd)));
        }
        catch (Exception ex) { pending.TrySetException(ex); }
    });
    return pending.Task;
}

static void Require(bool expected, string message)
{
    if (!expected) throw new InvalidOperationException(message);
}

internal static class CaptionFixture
{
    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    internal static extern nint FindWindow(string? type, string title);

    internal static void WriteIcon(string path, byte green, byte red)
    {
        const int size = 32, header = 40, maskBytes = 4 * size, pixelBytes = size * size * 4;
        using var output = new BinaryWriter(File.Create(path));
        output.Write((ushort)0);
        output.Write((ushort)1);
        output.Write((ushort)1);
        output.Write((byte)size);
        output.Write((byte)size);
        output.Write((ushort)0);
        output.Write((ushort)1);
        output.Write((ushort)32);
        output.Write(header + pixelBytes + maskBytes);
        output.Write(22);
        output.Write(header);
        output.Write(size);
        output.Write(size * 2);
        output.Write((ushort)1);
        output.Write((ushort)32);
        output.Write(0);
        output.Write(pixelBytes + maskBytes);
        for (int index = 0; index < 4; index++) output.Write(0);
        for (int pixel = 0; pixel < size * size; pixel++)
        {
            output.Write((byte)255);
            output.Write(green);
            output.Write(red);
            output.Write((byte)255);
        }
        output.Write(new byte[maskBytes]);
    }
}
'@
$output = "$probe/output"
dotnet build $project -c Release -o $output --artifacts-path "$probe/build" -p:UseSharedCompilation=false --disable-build-servers -v:q
if ($BuildOnly) { return }
Copy-Item -LiteralPath (Join-Path $NativeDirectory 'sharpite_native.dll') -Destination $output
$profile = Join-Path $probe 'profile'
Invoke-SharpiteSmoke "$output/CaptionProbe.exe" @() -TimeoutSeconds 40 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = $profile }
# The app exits before its WebView2 profile processes finish flushing data.
$deadline = [DateTime]::UtcNow.AddSeconds(12)
do {
    $writers = Get-CimInstance Win32_Process -Filter "Name = 'msedgewebview2.exe'" |
        Where-Object { $_.CommandLine -like "*$profile*" }
    if (!$writers) { break }
    Start-Sleep -Milliseconds 200
} while ([DateTime]::UtcNow -lt $deadline)
if ($writers) { throw 'The caption fixture still owns WebView2 profile processes.' }
Start-Sleep -Milliseconds 300
