#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $ExpectClassic,
    [switch] $NativeRendererOnly,
    [switch] $WithHostedExplorer,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
if (!$IsWindows) { throw 'This probe requires Windows.' }
if ($ExpectClassic -and $NativeRendererOnly) { throw 'Choose the classic tray or the WinUI renderer.' }
if ($WithHostedExplorer -and ($ExpectClassic -or $NativeRendererOnly)) {
    throw 'Choose the hosted Explorer proof or an independent renderer mode.'
}
if ($WithHostedExplorer -and !$BuildOnly -and ($RuntimeIdentifier -cne 'win-arm64' -or
    $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch')) {
    throw 'Explorer activation qualification requires a disposable ARM64 GitHub-hosted Windows runner.'
}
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
bool hostedExplorer = args.Contains("--hosted-explorer");
bool rendererOnly = hostedExplorer || args.Contains("--native-renderer-only");
if (hostedExplorer && (RuntimeInformation.ProcessArchitecture != Architecture.Arm64 ||
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
    Environment.GetEnvironmentVariable("SHARPITE_CI_RUNNER") != "github-hosted" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
    Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "ShadowNineX/Sharpite" ||
    Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") is not ("push" or "workflow_dispatch")))
    throw new PlatformNotSupportedException("Explorer activation qualification requires the disposable ARM64 runner.");
string? expectedRid = args.FirstOrDefault(arg => arg.StartsWith("--expect-rid=", StringComparison.Ordinal))?[13..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");
Console.WriteLine($"Windows {Environment.OSVersion.Version}; {RuntimeInformation.ProcessArchitecture}.");

int actions = 0, toggles = 0, nestedActions = 0;
int pointerActivations = 0, keyboardActivations = 0, otherActivations = 0;
var labels = new TrayFixture(suffix[..8]);
string tooltip = "WinUI tray probe " + suffix;
using var app = SharpiteApp.CreateBuilder(args)
    .Identity($"org.sharpite.probe.winui-tray.{suffix}", "WinUI tray probe")
    .MainWindow(window => window.Title("WinUI tray probe " + suffix))
    .UseTray(tray => tray.Tooltip(tooltip)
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
    _ = Task.Run(async () =>
    {
        try
        {
            if (hostedExplorer)
            {
                smoke.WaitingFor("Explorer notification area and fixture activation");
                await app.SetTrayTooltipAsync(tooltip).ConfigureAwait(false);
                Console.WriteLine("PASS: Explorer accepted modification of the registered Sharpite fixture icon.");
                labels.VerifyExplorer(tooltip, Activations);
            }
            labels.Verify(smoke, args.Contains("--expect-classic"), () => Volatile.Read(ref actions),
                () => Volatile.Read(ref toggles), () => Volatile.Read(ref nestedActions),
                Activations, rendererOnly ? OpenRenderer : null);
            smoke.Pass();
        }
        catch (Exception error) { smoke.Fail(error.ToString()); }
    });
};
app.Run();

(int Pointer, int Keyboard, int Other) Activations() =>
    (Volatile.Read(ref pointerActivations), Volatile.Read(ref keyboardActivations), Volatile.Read(ref otherActivations));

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

    internal void VerifyExplorer(string tooltip, Func<(int Pointer, int Keyboard, int Other)> activations)
    {
        nint dispatcher = Dispatcher();
        nint shell = GetShellWindow();
        nint taskbar = FindWindowW("Shell_TrayWnd", null);
        if (shell == 0 || taskbar == 0 || GetWindowThreadProcessId(shell, out uint shellProcess) == 0 ||
            GetWindowThreadProcessId(taskbar, out uint taskbarProcess) == 0 || shellProcess != taskbarProcess ||
            !ProcessIdToSessionId(shellProcess, out uint shellSession) ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out uint ownSession) || shellSession != ownSession ||
            !IsInputDesktop())
        {
            Console.WriteLine("UNAVAILABLE: Explorer taskbar and fixture are not on the same accessible input desktop.");
            return;
        }

        var id = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Owner = dispatcher, Id = 1 };
        int status = Shell_NotifyIconGetRect(in id, out var bounds);
        if (status != 0 || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
        {
            Console.WriteLine($"UNAVAILABLE: Explorer did not expose a live fixture icon rectangle (0x{status:x8}).");
            return;
        }
        Console.WriteLine("PASS: Explorer reported a nonempty rectangle for the registered Sharpite fixture icon.");

        // Windows does not guarantee a UI Automation element for a hidden or overflow icon.
        // Only invoke the one visible element with this fixture's tooltip and native rectangle.
        InvokePattern? invoke = null;
        try
        {
            var matches = AutomationElement.FromHandle(taskbar).FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, tooltip));
            if (matches.Count == 1)
            {
                var match = matches[0];
                var properties = match.Current;
                if (properties.ProcessId == shellProcess && properties.IsEnabled && !properties.IsOffscreen &&
                    match.TryGetClickablePoint(out var point) && point.X >= bounds.Left && point.X < bounds.Right &&
                    point.Y >= bounds.Top && point.Y < bounds.Bottom &&
                    match.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                    invoke = pattern as InvokePattern;
            }
        }
        catch (ElementNotAvailableException) { }
        if (invoke is null || GetShellWindow() != shell || FindWindowW("Shell_TrayWnd", null) != taskbar || !IsInputDesktop() ||
            Shell_NotifyIconGetRect(in id, out var currentBounds) != 0 || !currentBounds.Equals(bounds))
        {
            Console.WriteLine("UNAVAILABLE: Explorer did not expose the exact fixture icon as a visible invokable element.");
            return;
        }

        if (activations() != (0, 0, 0))
            throw new InvalidOperationException("The fixture already received tray input before invoking its Explorer icon.");
        invoke.Invoke();
        WaitFor(() => activations() != (0, 0, 0), "Explorer-delivered tray activation");
        if (activations() is not ((1, 0, 0) or (0, 1, 0)))
            throw new InvalidOperationException("Explorer did not deliver exactly one pointer or keyboard tray activation.");
        Console.WriteLine("PASS: Explorer delivered a primary activation for the registered Sharpite fixture icon.");
    }

    private static bool IsInputDesktop()
    {
        nint input = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (input == 0) return false;
        try
        {
            nint current = GetThreadDesktop(GetCurrentThreadId());
            if (current == 0) return false;
            if (current == input) return true;
            var inputName = DesktopName(input);
            return inputName is not null && string.Equals(inputName, DesktopName(current), StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(input); }
    }

    private static string? DesktopName(nint desktop)
    {
        var name = new StringBuilder(256);
        return GetUserObjectInformationW(desktop, 2, name, (uint)name.Capacity * sizeof(char), out _) != 0
            && name.Length > 0 ? name.ToString() : null;
    }

    internal void Verify(SmokeTest smoke, bool classic, Func<int> actions, Func<int> toggles, Func<int> nestedActions,
        Func<(int Pointer, int Keyboard, int Other)> activations, Action? openRenderer)
    {
        nint dispatcher = Dispatcher();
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

    private static nint Dispatcher() => Windows().Single(window =>
        ClassName(window) == "SharpiteWindow" && IsWindowVisible(window) == 0 && GetWindowTextLengthW(window) == 0);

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
    private struct IconIdentifier { public uint Size; public nint Owner; public uint Id; public Guid Guid; }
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
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string className, string? windowName);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern int CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetUserObjectInformationW(nint handle, int index, StringBuilder value, uint size, out uint needed);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(in IconIdentifier identifier, out Rect bounds);
}
'@

$arguments = @()
if ($ExpectClassic) { $arguments += '--expect-classic' }
if ($NativeRendererOnly) { $arguments += '--native-renderer-only' }
if ($WithHostedExplorer) { $arguments += '--hosted-explorer' }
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
if ($WithHostedExplorer) {
    $lines = @(Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 60 6>&1)
    $lines | ForEach-Object { Write-Host $_ }
    if ($env:GITHUB_STEP_SUMMARY) {
        $lines | ForEach-Object ToString | Where-Object { $_ -match '^(PASS:|UNAVAILABLE:)' } >> $env:GITHUB_STEP_SUMMARY
    }
    return
}
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 60
