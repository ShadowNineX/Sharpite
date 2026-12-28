#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier = 'win-x64'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
if (!$IsWindows -or (!$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'The live print preview probe requires a disposable GitHub-hosted Windows runner. Use -BuildOnly locally.'
}

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/windows-webview-print-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = Join-Path $probe 'WebViewPrintProbe.csproj'
$template = Get-Content "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content $project ($template.Replace('<TargetFramework>net11.0</TargetFramework>',
    "<TargetFramework>net11.0-windows</TargetFramework>`n    <UseWPF>true</UseWPF>`n    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>"))

Set-Content "$probe/frontend/index.html" @'
<!doctype html><meta charset="utf-8"><title>Sharpite printed page</title>
<p>SHARPITEPRINTFIXTURE9</p><script type="module" src="./print.js"></script>
'@
Set-Content "$probe/frontend/print.js" @'
import { desktop, failed, peerDenied, waitForPeer, cancelPreview, passed } from '/sharpite/bindings.js';
try {
    if (location.search === '?peer') {
        const denied = await desktop.webView.print().then(() => false, error => error.message === 'forbidden');
        if (!denied) throw new Error('The peer unexpectedly received the WebView print grant.');
        await peerDenied();
    } else {
        await waitForPeer();
        await desktop.webView.print();
        await cancelPreview();
        await desktop.webView.print();
        await cancelPreview();
        await passed();
    }
} catch (error) {
    await failed(String(error?.stack ?? error));
}
'@
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Sharpite;
using Sharpite.Samples;

if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
    throw new InvalidOperationException("Run the print fixture on a disposable GitHub-hosted Windows runner.");

using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.print." + Guid.NewGuid().ToString("N"), "WebView2 print fixture")
    .CaptureFrontendErrors()
    .MainWindow(window => window.Title(Probe.OwnerTitle).AllowDesktop(DesktopAccess.WebView))
    .Window("peer", window => window.Title(Probe.PeerTitle).Navigate("/?peer"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 55, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: WebView2 browser print preview opened for the granted owner, cancelled, and reopened.");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
smoke.Begin("print permission, preview and cancel");
app.Run();

/// <summary>Observes and cancels only the fixture's print preview.</summary>
public static partial class Probe
{
    private static readonly TaskCompletionSource peer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly string OwnerTitle = "Sharpite WebView2 print owner " + Guid.NewGuid().ToString("N");
    internal static readonly string PeerTitle = "Sharpite unprivileged print peer " + Guid.NewGuid().ToString("N");
    internal static SmokeTest Smoke = null!;

    /// <summary>Records the print request denied in the ungranted peer.</summary>
    [JsFunction] public static void PeerDenied() => peer.TrySetResult();

    /// <summary>Waits for the separate peer permission check.</summary>
    [JsFunction]
    public static async Task WaitForPeer()
    {
        await peer.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Task.Run(() =>
        {
            nint owner = FindWindow(null, OwnerTitle);
            nint peerWindow = FindWindow(null, PeerTitle);
            if (owner == 0 || peerWindow == 0)
                throw new InvalidOperationException("The print fixture owner and peer HWNDs were not found.");
            if (FindPreview(owner) is not null || FindPreview(peerWindow) is not null)
                throw new InvalidOperationException("A print preview was visible before the granted print request.");
        });
    }

    /// <summary>Invokes only the Cancel button in the fixture's native print UI.</summary>
    [JsFunction]
    public static Task CancelPreview() => Task.Run(async () =>
    {
        nint owner = FindWindow(null, OwnerTitle);
        if (owner == 0) throw new InvalidOperationException("The print fixture's owner HWND was not found.");
        var preview = await WaitForPreview(owner, expected: true);
        if (preview is null || !preview.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern))
            throw new InvalidOperationException("The preview Cancel button does not support UI Automation Invoke.");
        ((InvokePattern)pattern).Invoke();
        await WaitForPreview(owner, expected: false);
        Console.WriteLine("Observed and dismissed the fixture-owned browser print preview through UI Automation.");
    });

    private static async Task<AutomationElement?> WaitForPreview(nint owner, bool expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(12);
        do
        {
            try
            {
                var button = FindPreview(owner);
                if ((button is not null) == expected) return button;
            }
            catch (ElementNotAvailableException) { }
            await Task.Delay(150);
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException(expected ? "The browser print preview did not open." : "The browser print preview did not close.");
    }

    private static AutomationElement? FindPreview(nint owner)
    {
        var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
        foreach (AutomationElement window in windows)
        {
            nint hwnd = window.Current.NativeWindowHandle;
            if (hwnd == 0 || (hwnd != owner && GetAncestor(hwnd, 3) != owner)) continue;
            var buttons = window.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            AutomationElement? cancel = null;
            bool outputButton = false;
            foreach (AutomationElement button in buttons)
            {
                if (button.Current.IsOffscreen) continue;
                string name = button.Current.Name;
                if (name == "Cancel") cancel = button;
                if (name is "Print" or "Save") outputButton = true;
            }
            if (cancel is not null && outputButton) return cancel;
        }
        return null;
    }

    /// <summary>Reports a frontend test failure.</summary>
    [JsFunction] public static void Failed(string message) => Smoke.Fail(message);

    /// <summary>Confirms the frontend continued after cancelling the second preview.</summary>
    [JsFunction] public static void Passed() => Smoke.Pass();

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string? className, string windowName);

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint window, uint flags);
}
'@

$published = Join-Path $probe 'published'
dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $published -m:1 -p:UseSharedCompilation=false -v:q
$exe = Join-Path $published 'WebViewPrintProbe.exe'
if ($BuildOnly) { Write-Output $exe; return }
Invoke-SharpiteSmoke $exe -TimeoutSeconds 80 -Environment @{
    WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--lang=en-US --force-renderer-accessibility'
    WEBVIEW2_USER_DATA_FOLDER = Join-Path $probe 'browser-profile'
}
