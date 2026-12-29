#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $WithLocalProfile,
    [switch] $ContextDispatch,
    [switch] $ConfiguredAbout,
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
$probe = Join-Path $root "artifacts/application-roles-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$project = "$probe/ApplicationRolesProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/Program.cs" @'
using System.Reflection;
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

string? expectedRid = args.FirstOrDefault(arg => arg.StartsWith("--expect-rid=", StringComparison.Ordinal))?[13..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");
Console.WriteLine($"Application roles probe architecture: {RuntimeInformation.ProcessArchitecture} " +
    $"on {RuntimeInformation.OSArchitecture} ({RuntimeInformation.RuntimeIdentifier}).");

var key = Guid.NewGuid().ToString("N");
var appName = "Sharpite roles " + key;
var aboutMetadata = args.Contains("--configured-about", StringComparer.Ordinal) ? new AboutMetadata
{
    Name = "About fixture " + key,
    Version = "2.3.4",
    ShortVersion = "2.3",
    Authors = ["Áda", "保羅"],
    Comments = "Plain <application> comments.",
    License = "MIT",
    Website = new Uri("https://example.org/about"),
    WebsiteLabel = "Project page",
    Copyright = "© About fixture"
} : null;
var ownerTitle = "Roles owner " + key;
var peerTitle = "Roles peer " + key;
bool contextDispatch = args.Contains("--context-dispatch", StringComparer.Ordinal);
using var app = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.roles." + key, appName)
    .MainWindow(window => window.Title(ownerTitle))
    .Window("peer", window =>
    {
        window.Title(peerTitle);
        if (!contextDispatch)
            window.Menu(menu => menu.Submenu("Application", items => Probe.Roles(items, aboutMetadata)));
    })
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 35, error =>
{
    if (error is null)
    {
        string route = contextDispatch ? "context selection dispatch" : "menu";
        if (aboutMetadata is not null) route += " configured";
        Console.WriteLine($"PASS: Windows {route} About TaskDialog and invoking-window Hide");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
var ready = new HashSet<string>();
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += async window =>
{
    ready.Add(window.Name);
    if (ready.Count != 2 || !smoke.Begin("the Windows application role checks")) return;
    try
    {
        Action<ApplicationMenuRole>? context = null;
        if (contextDispatch)
        {
            var peer = app.GetWindow("peer");
            context = role => app.Dispatch(() => ContextSelection.Deliver(peer, role, aboutMetadata));
        }
        await Task.Run(() => Probe.Check(ownerTitle, peerTitle, aboutMetadata?.Name ?? appName, context, smoke));
        smoke.Pass();
    }
    catch (Exception error) { smoke.Fail(error.ToString()); }
};
app.Run();

internal static partial class Probe
{
    private const uint Command = 0x0111, TaskDialogClick = 0x0466, GetOwner = 4;
    private const nuint About = 1001, Hide = 1002, Ok = 1;

    internal static void Roles(MenuBuilder menu, AboutMetadata? metadata)
    {
        if (metadata is null) menu.ApplicationRole(ApplicationMenuRole.About);
        else menu.About(metadata);
        menu.ApplicationRole(ApplicationMenuRole.Hide);
    }

    internal static async Task Check(string ownerTitle, string peerTitle, string appName,
        Action<ApplicationMenuRole>? context, SmokeTest smoke)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        nint main = FindWindowW("SharpiteWindow", ownerTitle), invoking = FindWindowW("SharpiteWindow", peerTitle);
        if (!IsOurWindow(main) || !IsOurWindow(invoking) || !Visible(main) || !Visible(invoking))
            throw new InvalidOperationException("The fixture's two visible windows were not found.");

        smoke.WaitingFor("the About dialog owned by the invoking window");
        if (context is null) Send(invoking, Command, About);
        else context(ApplicationMenuRole.About);
        nint dialog;
        do
        {
            await Task.Delay(20, deadline.Token);
            dialog = FindWindowW("#32770", "About " + appName);
        }
        while (!IsOurWindow(dialog) || GetWindow(dialog, GetOwner) != invoking || !Visible(dialog));
        // Only a task dialog responds to TDM_CLICK_BUTTON. Post to our owned HWND, without sending desktop input.
        Send(dialog, TaskDialogClick, Ok);
        while (IsOurWindow(dialog)) await Task.Delay(20, deadline.Token);

        smoke.WaitingFor("the invoking window to hide");
        if (context is null) Send(invoking, Command, Hide);
        else context(ApplicationMenuRole.Hide);
        while (Visible(invoking)) await Task.Delay(20, deadline.Token);
        if (!IsOurWindow(invoking) || !IsOurWindow(main) || !Visible(main))
            throw new InvalidOperationException("Hide closed the invoking window or affected its peer.");
    }

    private static void Send(nint window, uint message, nuint value)
    {
        if (!IsOurWindow(window) || PostMessageW(window, message, value, 0) == 0)
            throw new InvalidOperationException("Could not post a command to the fixture window.");
    }

    private static bool IsOurWindow(nint window) => window != 0 &&
        GetWindowThreadProcessId(window, out uint process) != 0 && process == (uint)Environment.ProcessId;

    private static bool Visible(nint window) => IsWindowVisible(window) != 0;

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string className, string title);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);
    [LibraryImport("user32.dll")]
    private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32.dll")]
    private static partial int PostMessageW(nint window, uint message, nuint value, nint unused);
}

internal static class ContextSelection
{
    private const BindingFlags InstanceInternal = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo Pending = typeof(Window).GetField("contextMenu", InstanceInternal)
        ?? throw new MissingFieldException("Window.contextMenu");
    private static readonly MethodInfo Complete = typeof(Window).GetMethod("ContextSelected", InstanceInternal,
        [typeof(int)]) ?? throw new MissingMethodException("Window.ContextSelected");

    internal static void Deliver(Window owner, ApplicationMenuRole role, AboutMetadata? metadata)
    {
        // Supply the popup result at the managed completion boundary, without opening a menu at the desktop pointer.
        if (Pending.GetValue(owner) is not null)
            throw new InvalidOperationException("The fixture window already has a pending context menu.");
        var menu = new MenuBuilder();
        Probe.Roles(menu, metadata);
        object[] selection = [role == ApplicationMenuRole.About ? 0 : 1];
        Pending.SetValue(owner, menu);
        Complete.Invoke(owner, selection);
        if (Pending.GetValue(owner) is not null)
            throw new InvalidOperationException("The selected context menu was not consumed.");
        Complete.Invoke(owner, selection);
    }
}
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Windows application roles probe</title>'

$buildOptions = @('-c', 'Release', '-m:1', '-p:AllowUnsafeBlocks=true', '-p:UseSharedCompilation=false', '-p:NuGetAudit=false', '-v:q')
if ($RuntimeIdentifier) {
    dotnet publish $project @buildOptions -r $RuntimeIdentifier --self-contained true -o "$probe/publish"
    $program = "$probe/publish/ApplicationRolesProbe.exe"
} else {
    dotnet build $project @buildOptions
    $program = "$probe/bin/Release/net11.0/ApplicationRolesProbe.exe"
}
if ($BuildOnly) { $program; return }
$expectedRid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else {
    [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
$arguments = @("--expect-rid=$expectedRid")
if ($ContextDispatch) { $arguments += '--context-dispatch' }
if ($ConfiguredAbout) { $arguments += '--configured-about' }
Invoke-SharpiteSmoke $program $arguments -TimeoutSeconds 65 -Environment @{
    WEBVIEW2_USER_DATA_FOLDER = "$probe/webview-profile"
}
