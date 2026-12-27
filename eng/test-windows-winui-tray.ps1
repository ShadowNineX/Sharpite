#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $ExpectClassic,
    [switch] $NativeRendererOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
if (!$IsWindows) { throw 'This probe requires Windows.' }
if ($ExpectClassic -and $NativeRendererOnly) { throw 'Choose the classic tray or the WinUI renderer.' }
if (!$BuildOnly -and !$ExpectClassic -and [Environment]::OSVersion.Version.Build -lt 22000) {
    throw 'The WinUI probe requires Windows 11. Use -ExpectClassic to test the fallback.'
}
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profile.' }

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/winui-tray-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/WinUiTrayProbe.csproj"
$template = Get-Content "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content $project ($template.Replace('<TargetFramework>net11.0</TargetFramework>',
    "<TargetFramework>net11.0-windows</TargetFramework>`n    <UseWPF>true</UseWPF>"))
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>WinUI tray probe</title>'
Set-Content "$probe/Program.cs" @'
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Sharpite;
using Sharpite.Samples;

var suffix = Guid.NewGuid().ToString("N");
bool rendererOnly = args.Contains("--native-renderer-only");
string? expectedRid = args.FirstOrDefault(arg => arg.StartsWith("--expect-rid=", StringComparison.Ordinal))?[13..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");
Console.WriteLine($"Windows {Environment.OSVersion.Version}; {RuntimeInformation.ProcessArchitecture}.");

int actions = 0, toggles = 0, nestedActions = 0;
int pointerActivations = 0, keyboardActivations = 0, otherActivations = 0;
var labels = new TrayFixture(suffix[..8]);
using var app = SharpiteApp.CreateBuilder(args)
    .Identity($"org.sharpite.probe.winui-tray.{suffix}", "WinUI tray probe")
    .MainWindow(window => window.Title("WinUI tray probe " + suffix))
    .UseTray(tray => tray.Tooltip("WinUI tray probe " + suffix)
        .OnActivated((_, input) =>
        {
            if (input == TrayActivationSource.Pointer) Interlocked.Increment(ref pointerActivations);
            else if (input == TrayActivationSource.Keyboard) Interlocked.Increment(ref keyboardActivations);
            else Interlocked.Increment(ref otherActivations);
        })
        .Menu(menu => menu
        .Item(labels.Command, () => Interlocked.Increment(ref actions))
        .Disabled(labels.Disabled)
        .Checkbox(labels.Checked, true, value => Interlocked.Add(ref toggles, value ? 10 : 1))
        .Separator()
        .Submenu(labels.Submenu, child => child.Item(labels.Nested, () => Interlocked.Increment(ref nestedActions)))))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine(rendererOnly ? "PASS: WinUI 3 renderer opened repeatedly and verified commands, checkbox, submenu and dismissal" :
            args.Contains("--expect-classic")
            ? "PASS: classic Windows tray popup opened and dismissed after direct pointer and keyboard activation"
            : "PASS: WinUI 3 tray opened repeatedly and verified direct activation, commands, checkbox, submenu and dismissal");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window =>
{
    if (!smoke.Begin("fixture-owned tray dispatcher")) return;
    _ = Task.Run(() =>
    {
        try
        {
            labels.Verify(smoke, args.Contains("--expect-classic"), () => Volatile.Read(ref actions),
                () => Volatile.Read(ref toggles), () => Volatile.Read(ref nestedActions),
                () => (Volatile.Read(ref pointerActivations), Volatile.Read(ref keyboardActivations), Volatile.Read(ref otherActivations)),
                rendererOnly ? OpenRenderer : null);
            smoke.Pass();
        }
        catch (Exception error) { smoke.Fail(error.ToString()); }
    });
};
app.Run();

// Disposable runners can reject icon registration while still hosting a real
// WinUI flyout. Exercise the same managed host and native renderer separately.
void OpenRenderer() => app.Dispatch(() =>
{
    const BindingFlags appAccess = BindingFlags.Instance | BindingFlags.NonPublic;
    const BindingFlags hostAccess = BindingFlags.Static | BindingFlags.NonPublic;
    var menu = typeof(SharpiteApp).GetMethod("CurrentMenu", appAccess)!.Invoke(app, [0]);
    var commands = typeof(MenuBuilder).GetProperty("Labels", appAccess)!.GetValue(menu);
    var host = typeof(SharpiteApp).Assembly.GetType("Sharpite.WindowsHost", throwOnError: true)!;
    host.GetMethod("ReplaceTrayMenu", hostAccess)!.Invoke(null, [commands]);
    host.GetMethod("ShowTray", hostAccess)!.Invoke(null, null);
});

internal sealed class TrayFixture(string suffix)
{
    internal string Command => "Run command " + suffix;
    internal string Disabled => "Unavailable " + suffix;
    internal string Checked => "Checked option " + suffix;
    internal string Submenu => "More actions " + suffix;
    internal string Nested => "Run nested command " + suffix;
    private const uint TrayCallback = 0x8002, CancelMode = 0x001f;
    private const uint ContextMenu = 0x007b, KeyDown = 0x0100, KeyUp = 0x0101;
    private const uint LeftButtonUp = 0x0202, PointerSelect = 0x0400, KeyboardSelect = 0x0401;
    private const uint Escape = 0x1b;

    internal void Verify(SmokeTest smoke, bool classic, Func<int> actions, Func<int> toggles, Func<int> nestedActions,
        Func<(int Pointer, int Keyboard, int Other)> activations, Action? openRenderer)
    {
        nint dispatcher = Windows().Single(window =>
            ClassName(window) == "SharpiteWindow" && IsWindowVisible(window) == 0 && GetWindowTextLengthW(window) == 0);
        Action open = openRenderer ?? (() => Open(dispatcher));
        try
        {
            if (openRenderer is null)
            {
                smoke.WaitingFor("direct tray activation");
                Send(dispatcher, TrayCallback, 0, (nint)((1 << 16) | LeftButtonUp));
                Send(dispatcher, TrayCallback, 0, (nint)((1 << 16) | PointerSelect));
                Send(dispatcher, TrayCallback, 0, (nint)((1 << 16) | KeyboardSelect));
                WaitFor(() => activations() == (1, 1, 0), "pointer and keyboard activation callbacks");
            }
            smoke.WaitingFor(classic ? "classic tray menu" : "native WinUI menu");
            open();
            if (classic)
            {
                WaitFor(() => VisibleWindows().Any(window => ClassName(window) == "#32768"), "classic tray menu");
                Send(dispatcher, CancelMode, 0, 0);
                WaitFor(() => VisibleWindows().All(window => ClassName(window) != "#32768"), "classic dismissal");
                if (activations() != (1, 1, 0))
                    throw new InvalidOperationException("The classic context menu raised a primary activation.");
                return;
            }

            var command = Find(Command, "MenuFlyoutItem");
            var disabled = Find(Disabled, "MenuFlyoutItem");
            var checkbox = Find(Checked, "ToggleMenuFlyoutItem");
            _ = Find(Submenu, "MenuFlyoutSubItem");
            if (!command.Current.IsEnabled || disabled.Current.IsEnabled ||
                Pattern<TogglePattern>(checkbox, TogglePattern.Pattern).Current.ToggleState != ToggleState.On)
                throw new InvalidOperationException("The WinUI flyout exposed the wrong enabled or checked state.");
            Console.WriteLine($"WinUI control: {command.Current.FrameworkId}/{command.Current.ClassName}.");

            smoke.WaitingFor("command activation and tray menu reopening");
            Pattern<InvokePattern>(command, InvokePattern.Pattern).Invoke();
            WaitFor(() => actions() == 1, "tray command callback");
            WaitForDismissal("command dismissal");

            open();
            checkbox = Find(Checked, "ToggleMenuFlyoutItem");
            Pattern<TogglePattern>(checkbox, TogglePattern.Pattern).Toggle();
            WaitFor(() => toggles() == 1, "checkbox callback");
            WaitForDismissal("toggle dismissal");

            smoke.WaitingFor("updated checkbox and submenu command");
            open();
            checkbox = Find(Checked, "ToggleMenuFlyoutItem");
            if (Pattern<TogglePattern>(checkbox, TogglePattern.Pattern).Current.ToggleState != ToggleState.Off)
                throw new InvalidOperationException("The checkbox remained checked after reopening.");
            var submenu = Find(Submenu, "MenuFlyoutSubItem");
            submenu.SetFocus();
            Pattern<ExpandCollapsePattern>(submenu, ExpandCollapsePattern.Pattern).Expand();
            Pattern<InvokePattern>(Find(Nested, "MenuFlyoutItem"), InvokePattern.Pattern).Invoke();
            WaitFor(() => nestedActions() == 1, "nested tray command callback");
            WaitForDismissal("submenu dismissal");

            smoke.WaitingFor("keyboard dismissal");
            open();
            command = Find(Command, "MenuFlyoutItem");
            command.SetFocus();
            var input = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
            uint thread = GetWindowThreadProcessId(dispatcher, out _);
            if (GetGUIThreadInfo(thread, ref input) == 0 || !Owned(input.Focus))
                throw new InvalidOperationException("The WinUI menu has no fixture-owned keyboard focus.");
            Send(input.Focus, KeyDown, Escape, 1);
            Send(input.Focus, KeyUp, Escape, unchecked((nint)0xc0000001));
            WaitForDismissal("Escape dismissal");
            if (actions() != 1 || toggles() != 1 || nestedActions() != 1)
                throw new InvalidOperationException("Menu dismissal generated an extra callback.");
            if (openRenderer is null && activations() != (1, 1, 0))
                throw new InvalidOperationException("The WinUI context menu raised a primary activation.");
        }
        finally
        {
            // Release a fallback popup's modal loop even on a failed WinUI assertion.
            if (VisibleWindows().Any(window => ClassName(window) == "#32768"))
                Send(dispatcher, CancelMode, 0, 0);
        }
    }

    private static void Open(nint dispatcher)
    {
        // Address only this fixture. Version 4 shell events carry the icon ID and position.
        // Use the active pointer as the anchor without moving the system cursor.
        if (GetCursorPos(out var cursor) == 0) throw new InvalidOperationException("No interactive desktop cursor.");
        nuint position = (ushort)cursor.X | ((nuint)(ushort)cursor.Y << 16);
        Send(dispatcher, TrayCallback, position, (nint)((1 << 16) | ContextMenu));
    }

    private static void WaitForDismissal(string stage) => WaitFor(() =>
        VisibleWindows().All(window => ClassName(window) != "Microsoft.UI.Content.PopupWindowSiteBridge"), stage);

    private static AutomationElement Find(string text, string expectedClass)
    {
        AutomationElement? found = null;
        WaitFor(() =>
        {
            if (VisibleWindows().Any(window => ClassName(window) == "#32768"))
                throw new InvalidOperationException("The fixture opened classic TrackPopupMenu (#32768) instead of a WinUI MenuFlyout.");
            found = FindVisible(text);
            return found is not null;
        }, $"{expectedClass} \"{text}\"");
        string actualClass = found!.Current.ClassName;
        if (actualClass != expectedClass)
            throw new InvalidOperationException($"Expected WinUI {expectedClass} for {text}, found {actualClass}.");
        return found;
    }

    private static AutomationElement? FindVisible(string text)
    {
        var criterion = new PropertyCondition(AutomationElement.NameProperty, text);
        foreach (nint window in VisibleWindows())
        {
            // These are the app frame and the native popup surfaces respectively.
            if (ClassName(window) == "SharpiteWindow") continue;
            try
            {
                var match = AutomationElement.FromHandle(window).FindFirst(TreeScope.Subtree, criterion);
                if (match is not null && match.Current.ProcessId == Environment.ProcessId && !match.Current.IsOffscreen)
                    return match;
            }
            catch (ElementNotAvailableException) { }
        }
        return null;
    }

    private static T Pattern<T>(AutomationElement element, AutomationPattern pattern) where T : class =>
        element.TryGetCurrentPattern(pattern, out var value) && value is T typed
            ? typed : throw new InvalidOperationException($"{element.Current.Name} does not expose {pattern.ProgrammaticName}.");

    private static void WaitFor(Func<bool> condition, string stage)
    {
        if (!SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(5)))
            throw new TimeoutException($"Timed out at {stage}. Visible fixture HWND classes: " +
                string.Join(", ", VisibleWindows().Select(ClassName)));
    }

    private static IReadOnlyList<nint> Windows()
    {
        var windows = new List<nint>();
        _ = EnumWindows((window, _) => { if (Owned(window)) windows.Add(window); return true; }, 0);
        return windows;
    }

    private static IEnumerable<nint> VisibleWindows() => Windows().Where(window => IsWindowVisible(window) != 0);
    private static bool Owned(nint window) =>
        window != 0 && GetWindowThreadProcessId(window, out uint pid) != 0 && pid == Environment.ProcessId;

    private static string ClassName(nint window)
    {
        var name = new StringBuilder(256);
        _ = GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    private static void Send(nint window, uint message, nuint wp, nint lp)
    {
        if (!Owned(window) || PostMessageW(window, message, wp, lp) == 0)
            throw new InvalidOperationException($"Could not send fixture message 0x{message:x}.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretBounds;
    }

    private delegate bool WindowVisitor(nint window, nint data);
    [DllImport("user32.dll")] private static extern int EnumWindows(WindowVisitor visitor, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int maximum);
    [DllImport("user32.dll")] private static extern int IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(nint window);
    [DllImport("user32.dll")] private static extern int GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern int GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern int PostMessageW(nint window, uint message, nuint wParam, nint lParam);
}
'@

$arguments = @()
if ($ExpectClassic) { $arguments += '--expect-classic' }
if ($NativeRendererOnly) { $arguments += '--native-renderer-only' }
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q
    $arguments += "--expect-rid=$RuntimeIdentifier"
} else {
    $output = "$probe/bin/Release/net11.0-windows"
    dotnet build $project -c Release -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/WinUiTrayProbe.exe"
if ($BuildOnly) { $exe; return }
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 60
