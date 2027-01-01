#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $WithLocalProfile,
    [string] $NativeDll,
    [string] $ArtifactsPath = $env:CODEX_BUILD_OUT,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and !$WithLocalProfile -and
    ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted'))) {
    throw 'Use -BuildOnly, pass -WithLocalProfile to test only the fixture windows, or use a disposable GitHub-hosted desktop.'
}
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root 'artifacts' }
$probe = Join-Path $ArtifactsPath "picker-filters-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/picker", "$probe/profile" | Out-Null
$project = "$probe/PickerFilterProbe.csproj"
$projectXml = Get-Content -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Raw
Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root)).Replace(
    '<TargetFramework>net11.0</TargetFramework>', "<TargetFramework>net11.0-windows</TargetFramework>`n    <UseWPF>true</UseWPF>")
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Picker filter probe</title>'
Set-Content "$probe/Program.cs" @'
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Sharpite;
using Sharpite.Samples;

const string ridArgument = "--expect-rid=";
string? rid = args.FirstOrDefault(value => value.StartsWith(ridArgument, StringComparison.Ordinal))?[ridArgument.Length..];
if (rid is not null && rid != RuntimeInformation.RuntimeIdentifier)
    throw new InvalidOperationException($"Expected {rid}, got {RuntimeInformation.RuntimeIdentifier}.");
string folder = args.First(value => value.StartsWith("--folder=", StringComparison.Ordinal))["--folder=".Length..];
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.picker." + Guid.NewGuid().ToString("N"), "Windows picker filters").Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: native Open and Save filter controls preserve group order, default and switching; both cancelled");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += window =>
{
    if (window.Name == "main" && smoke.Begin("the native picker controls"))
        _ = Task.Run(() => Filters.Verify(window, folder, smoke));
};
app.Run();

internal static class Filters
{
    private const uint GetCount = 0x0146, GetSelection = 0x0147, GetText = 0x0148,
        GetTextLength = 0x0149, Close = 0x0010;
    private static readonly string[] Names = ["Probe images", "Probe archives"];
    private static readonly string[] Patterns = ["*.png;*.jpg", "*.zip"];

    internal static async Task Verify(Window window, string folder, SmokeTest smoke)
    {
        try
        {
            foreach (bool save in new[] { false, true })
            {
                string title = "Sharpite fixture " + (save ? "Save " : "Open ") + Guid.NewGuid().ToString("N");
                smoke.WaitingFor(title);
                var options = new FileDialogOptions
                {
                    Title = title, InitialDirectory = folder,
                    Filters = [
                        new() { Name = Names[0], Extensions = ["png", "jpg"] },
                        new() { Name = Names[1], Extensions = ["zip"] }
                    ]
                };
                var operation = save ? window.SaveFileAsync("fixture", options) : window.PickFileAsync(options);
                nint dialog = 0;
                try
                {
                    dialog = WaitFor(() => Own(FindWindowW("#32770", title)), "fixture dialog");
                    nint control = WaitFor(() => FindFilter(dialog), "two-group native ComboBox");
                    if (Send(control, GetSelection) != 0) throw new InvalidOperationException("The first filter was not selected by default.");
                    SelectSecondFilter(control);
                    if (Send(control, GetSelection) != 1 || !MatchesLabel(ReadText(control, 1), 1))
                        throw new InvalidOperationException("The picker did not retain the second filter.");
                }
                finally
                {
                    if (Own(dialog) != 0 && !PostMessageW(dialog, Close, 0, 0))
                        throw new InvalidOperationException("Could not close the fixture picker.");
                }
                if (await operation.WaitAsync(TimeSpan.FromSeconds(7)) is not null || Directory.EnumerateFileSystemEntries(folder).Any())
                    throw new InvalidOperationException("Cancelling returned a selection or changed the fixture folder.");
            }
            smoke.Pass();
        }
        catch (Exception error) { smoke.Fail(error.Message); }
    }

    private static void SelectSecondFilter(nint control)
    {
        if (Own(control) == 0) throw new InvalidOperationException("The fixture filter control was destroyed.");
        var combo = AutomationElement.FromHandle(control);
        var items = combo.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
            .Cast<AutomationElement>().Where(item => item.Current.ProcessId == Environment.ProcessId).ToArray();
        if (items.Length != 2 || !MatchesLabel(items[0].Current.Name, 0) || !MatchesLabel(items[1].Current.Name, 1))
            throw new InvalidOperationException("The picker did not expose both ordered filter choices.");
        if (!items[1].TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selection))
            throw new InvalidOperationException("The second native filter does not expose a selection action.");
        ((SelectionItemPattern)selection).Select();
    }

    private static nint FindFilter(nint dialog)
    {
        var candidates = new List<nint>();
        EnumChildWindows(dialog, (child, _) =>
        {
            var name = new StringBuilder(32);
            if (Own(child) != 0 && GetClassNameW(child, name, name.Capacity) != 0 &&
                name.ToString().Equals("ComboBox", StringComparison.OrdinalIgnoreCase))
                candidates.Add(child);
            return true;
        }, 0);
        return candidates.FirstOrDefault(child => Send(child, GetCount) == 2 &&
            MatchesLabel(ReadText(child, 0), 0) && MatchesLabel(ReadText(child, 1), 1));
    }

    // Recent Windows builds append the wildcard to the display name.
    private static bool MatchesLabel(string label, int index) =>
        label == Names[index] || label == $"{Names[index]} ({Patterns[index]})";

    private static string ReadText(nint control, nuint index)
    {
        int length = (int)Send(control, GetTextLength, index);
        if (length is < 0 or > 1024) return string.Empty;
        nint memory = Marshal.AllocHGlobal(checked((length + 1) * sizeof(char)));
        try
        {
            if (Own(control) == 0) throw new InvalidOperationException("The fixture filter control was destroyed.");
            // Keep the text buffer alive through delivery. The outer fixture handles a hung desktop.
            int count = (int)SendMessageW(control, GetText, index, memory);
            return count == length ? Marshal.PtrToStringUni(memory, count) : string.Empty;
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    private static nint WaitFor(Func<nint> check, string stage)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(8))
        {
            if (check() is var handle && handle != 0) return handle;
            Thread.Sleep(40);
        }
        throw new TimeoutException($"Timed out waiting for {stage}.");
    }

    private static nint Own(nint handle) =>
        handle != 0 && GetWindowThreadProcessId(handle, out uint pid) != 0 && pid == (uint)Environment.ProcessId ? handle : 0;

    private static nint Send(nint handle, uint message, nuint wparam = 0, nint lparam = 0)
    {
        if (Own(handle) == 0 || SendMessageTimeoutW(handle, message, wparam, lparam, 2, 2000, out nint result) == 0)
            throw new InvalidOperationException("A fixture control did not respond.");
        return result;
    }

    private delegate bool WindowVisitor(nint hwnd, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowW(string cls, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, StringBuilder name, int maximum);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint window, WindowVisitor callback, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, uint message, nuint wparam, nint lparam);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint window, uint message, nuint wparam, nint lparam);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint window, uint message, nuint wparam, nint lparam, uint flags, uint timeout, out nint result);
}
'@
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $output --artifacts-path "$probe/build" -m:1 -p:UseSharedCompilation=false -v:q
} else {
    $output = "$probe/output"
    dotnet build $project -c Release -o $output --artifacts-path "$probe/build" -m:1 -p:UseSharedCompilation=false -v:q
}
$exe = "$output/PickerFilterProbe.exe"
if ($BuildOnly) { $exe; return }
if ($NativeDll) { Copy-Item -LiteralPath $NativeDll -Destination (Join-Path $output 'sharpite_native.dll') -Force }
$arguments = @("--folder=$probe/picker"; if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" })
$profile = Join-Path $probe 'profile'
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 75 -Environment @{ WEBVIEW2_USER_DATA_FOLDER = $profile }
# The app exits before its WebView2 profile processes finish flushing data.
$deadline = [DateTime]::UtcNow.AddSeconds(12)
do {
    $writers = Get-CimInstance Win32_Process -Filter "Name = 'msedgewebview2.exe'" |
        Where-Object { $_.CommandLine -like "*$profile*" }
    if (!$writers) { break }
    Start-Sleep -Milliseconds 200
} while ([DateTime]::UtcNow -lt $deadline)
if ($writers) { throw 'The picker filter fixture still owns WebView2 profile processes.' }
Start-Sleep -Milliseconds 300
