#Requires -Version 7.3
param(
    [switch] $BuildOnly, [switch] $Chromium, [switch] $WithLocalProfile,
    [ValidateSet('win-x86', 'win-x64', 'win-arm64')] [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and !$WithLocalProfile -and
    ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'This Windows probe requires -BuildOnly, -WithLocalProfile or a disposable hosted desktop.'
}
if (!$BuildOnly -and $env:WEBVIEW2_USER_DATA_FOLDER) { throw 'Clear WEBVIEW2_USER_DATA_FOLDER to isolate the probe profile.' }

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/dialog-severity-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/DialogSeverityProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

string? expectedRid = args.FirstOrDefault(arg => arg.StartsWith("--expect-rid=", StringComparison.Ordinal))?[13..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");
Console.WriteLine($"Dialog probe process architecture: {RuntimeInformation.ProcessArchitecture} ({RuntimeInformation.RuntimeIdentifier}).");

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.dialog-severity." + Guid.NewGuid().ToString("N"), "Windows dialog severity probe")
    .UseBackend(args.Contains("--chromium") ? WebViewBackend.Chromium : WebViewBackend.System)
    .MainWindow(window => window.Title(Probe.OwnerTitle))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: native Windows dialog severity, owner, buttons and managed results");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += async window =>
{
    if (!smoke.Begin("the Windows dialog checks")) return;
    try
    {
        await Probe.CheckAlert(window, smoke, null);
        await Probe.CheckAlert(window, smoke, DialogMessageKind.Info);
        await Probe.CheckConfirm(window, smoke, null, false);
        await Probe.CheckConfirm(window, smoke, DialogMessageKind.Warning, false);
        await Probe.CheckConfirm(window, smoke, DialogMessageKind.Error, true);
        smoke.Pass();
    }
    catch (Exception error) { smoke.Fail(error.ToString()); }
};
app.Run();

internal static partial class Probe
{
    internal static readonly string OwnerTitle = "Sharpite dialog probe " + Guid.NewGuid().ToString("N");
    private const int Ok = 1, Cancel = 2;
    private const uint GetOwner = 4, Command = 0x0111, StaticGetIcon = 0x0171, AbortIfHung = 0x0002;
    private const int WindowStyle = -16, StaticTypeMask = 0x1f, StaticIcon = 3;

    internal static async Task CheckAlert(Window window, SmokeTest smoke, DialogMessageKind? severity)
    {
        string title = $"{OwnerTitle} alert {severity?.ToString() ?? "default"}";
        smoke.WaitingFor(title);
        Task observer = Observe(title, confirm: false, icon: severity is not null, button: Ok);
        if (severity is { } level) await window.AlertAsync(title, "Fixture alert", level);
        else window.Alert(title, "Fixture alert");
        await observer;
    }

    internal static async Task CheckConfirm(Window window, SmokeTest smoke, DialogMessageKind? severity, bool accept)
    {
        string title = $"{OwnerTitle} confirm {severity?.ToString() ?? "default"}";
        smoke.WaitingFor(title);
        Task observer = Observe(title, confirm: true, icon: true, button: accept ? Ok : Cancel);
        bool result = severity is { } level ? await window.ConfirmAsync(title, "Fixture confirmation", level)
            : await window.ConfirmAsync(title, "Fixture confirmation");
        await observer;
        if (result != accept) throw new InvalidOperationException($"{title} returned {result} after selecting {(accept ? "OK" : "Cancel")}.");
    }

    private static Task Observe(string title, bool confirm, bool icon, int button) => Task.Run(async () =>
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            while (true)
            {
                nint owner = FindWindowW("SharpiteWindow", OwnerTitle);
                nint dialog = FindWindowW("#32770", title);
                if (OwnedByUs(owner) && OwnedByUs(dialog) && GetWindow(dialog, GetOwner) == owner && IsWindowVisible(dialog) != 0)
                {
                    CheckAndDismiss(dialog, title, confirm, icon, button);
                    while (IsWindow(dialog) != 0) await Task.Delay(20, deadline.Token);
                    return;
                }
                await Task.Delay(20, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"Did not observe fixture-owned dialog {title} open and close.");
        }
    });

    private static bool OwnedByUs(nint window) => window != 0 &&
        GetWindowThreadProcessId(window, out uint process) != 0 && process == (uint)Environment.ProcessId;

    private static void CheckAndDismiss(nint dialog, string title, bool confirm, bool icon, int button)
    {
        nint ok = GetDlgItem(dialog, Ok), cancel = GetDlgItem(dialog, Cancel);
        bool okVisible = ok != 0 && IsWindowVisible(ok) != 0;
        bool cancelVisible = cancel != 0 && IsWindowVisible(cancel) != 0;
        bool okEnabled = okVisible && IsWindowEnabled(ok) != 0;
        bool cancelEnabled = cancelVisible && IsWindowEnabled(cancel) != 0;
        try
        {
            // Some native single-button templates expose the only control as IDCANCEL.
            // Confirmations still need two separate, enabled controls.
            bool expected = confirm
                ? okEnabled && cancelEnabled
                : okVisible != cancelVisible && (okEnabled || cancelEnabled);
            if (!expected)
                throw new InvalidOperationException($"Unexpected buttons for {title}: " +
                    $"OK present={ok != 0}, visible={okVisible}, enabled={okEnabled}, style=0x{(ok != 0 ? GetWindowLongW(ok, WindowStyle) : 0):X8}; " +
                    $"Cancel present={cancel != 0}, visible={cancelVisible}, enabled={cancelEnabled}, style=0x{(cancel != 0 ? GetWindowLongW(cancel, WindowStyle) : 0):X8}.");
            if (HasIcon(dialog) != icon) throw new InvalidOperationException($"Unexpected severity icon presence for {title}.");
        }
        finally
        {
            // BN_CLICKED is zero. Notify only the fixture dialog and leave foreground input alone.
            bool chooseCancel = cancelEnabled && (button == Cancel || !okEnabled);
            if (PostMessageW(dialog, Command, (nuint)(chooseCancel ? Cancel : Ok), chooseCancel ? cancel : ok) == 0)
                throw new InvalidOperationException($"Could not dismiss {title}.");
        }
    }

    private static bool HasIcon(nint dialog)
    {
        nint child = 0;
        for (int i = 0; i < 16; i++)
        {
            child = FindWindowExW(dialog, child, "Static", null);
            if (child == 0) return false;
            if ((GetWindowLongW(child, WindowStyle) & StaticTypeMask) != StaticIcon) continue;
            if (SendMessageTimeoutW(child, StaticGetIcon, 0, 0, AbortIfHung, 500, out nuint icon) == 0)
                throw new InvalidOperationException("Could not read the dialog static control.");
            if (icon != 0) return true;
        }
        throw new InvalidOperationException("Unexpected number of dialog static controls.");
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string className, string title);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowExW(nint parent, nint after, string className, string? title);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);
    [LibraryImport("user32.dll")]
    private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32.dll")]
    private static partial int IsWindowEnabled(nint window);
    [LibraryImport("user32.dll")]
    private static partial int IsWindow(nint window);
    [LibraryImport("user32.dll")]
    private static partial int GetWindowLongW(nint window, int index);
    [LibraryImport("user32.dll")]
    private static partial nint GetDlgItem(nint dialog, int id);
    [LibraryImport("user32.dll")]
    private static partial int PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")]
    private static partial nint SendMessageTimeoutW(nint window, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Windows dialog severity probe</title>'

$options = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($RuntimeIdentifier) {
    $output = "$probe/publish"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:AllowUnsafeBlocks=true -p:UseSharedCompilation=false -v:q @options
    $program = "$output/DialogSeverityProbe.exe"
} else {
    dotnet build $project -c Release -m:1 -p:AllowUnsafeBlocks=true -p:UseSharedCompilation=false -v:q @options
    $program = "$probe/bin/Release/net11.0/DialogSeverityProbe.exe"
}
if ($BuildOnly) { $program; return }
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
    [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
$flags = @(
    if ($Chromium) { '--chromium' }
    "--expect-rid=$rid"
)
Invoke-SharpiteSmoke $program $flags -TimeoutSeconds 75
