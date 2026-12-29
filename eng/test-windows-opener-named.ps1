#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')]
    [string] $RuntimeIdentifier = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [string] $ArtifactsPath
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or
    $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch'))) {
    throw 'Live named Opener registration requires a disposable trusted GitHub-hosted Windows runner.'
}

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$scheme = "sharpiteopener$id"
$privateExtension = ".$scheme"
$parent = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { Join-Path $root 'artifacts' }
$probe = Join-Path $parent "windows-opener-named-$id"
$project = Join-Path $probe 'WindowsNamedOpenerProbe.csproj'
$published = Join-Path $probe 'published'
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
$demo = Get-Content -Raw -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj"
$demo.Replace('../../', "$([Security.SecurityElement]::Escape($root))/") | Set-Content -LiteralPath $project

Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsWindows()) return 2;
string directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
string config = Path.Combine(directory, "fixture.json");
if (!File.Exists(config)) return 2;
var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config));
if (fixture is null || !Guid.TryParseExact(fixture.Id, "N", out _) ||
    Path.GetFileName(Path.GetDirectoryName(directory)) != $"windows-opener-named-{fixture.Id}")
    return 2;

// The registered apphosts record raw arguments inside the private fixture directory.
string? image = Path.GetFileName(Environment.ProcessPath);
if (image is not "WindowsNamedOpenerProbe.exe")
{
    string[] roles = ["selected", "decoy", "unregistered"];
    string? role = Array.Find(roles, role => image == Fixture.ImageName(role, fixture.Id));
    if (role is null) return 2;
    string capture = Path.Combine(directory, $"dispatch-{role}-{Guid.NewGuid():N}.json");
    File.WriteAllText(capture + ".tmp", JsonSerializer.Serialize(args));
    File.Move(capture + ".tmp", capture);
    return 0;
}

if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
    Environment.GetEnvironmentVariable("SHARPITE_CI_RUNNER") != "github-hosted" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
    Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "ShadowNineX/Sharpite" ||
    Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") is not ("push" or "workflow_dispatch") ||
    fixture.Rid != RuntimeInformation.RuntimeIdentifier)
    return 2;

string selected = Path.Combine(directory, Fixture.ImageName("selected", fixture.Id));
string decoy = Path.Combine(directory, Fixture.ImageName("decoy", fixture.Id));
string unregistered = Path.Combine(directory, Fixture.ImageName("unregistered", fixture.Id));
if (args is ["--inspect", "before" or "registered" or "clean"])
{
    var inventory = ShellInventory.Read(fixture.Scheme, fixture.PrivateExtension, selected, decoy, unregistered);
    File.WriteAllText(Path.Combine(directory, $"inventory-{args[1]}.json"), JsonSerializer.Serialize(inventory));
    Console.WriteLine("PASS: collected read-only Shell association inventory");
    return 0;
}
if (args is not ["--check", _, _, _] || !bool.TryParse(args[1], out bool urlAvailable) ||
    !bool.TryParse(args[2], out bool fileAvailable) || !bool.TryParse(args[3], out bool privateAvailable)) return 2;

Probe.Requests = [fixture.AllowedUrl, fixture.DeniedUrl, fixture.AllowedFile, fixture.DeniedFile, fixture.PrivateFile,
    urlAvailable ? "yes" : "no", fileAvailable ? "yes" : "no", privateAvailable ? "yes" : "no"];
using var app = SharpiteApp.CreateBuilder()
    .Identity($"org.sharpite.probe.namedopener.{fixture.Id}", "Windows named Opener probe")
    .UseBackend(WebViewBackend.System)
    .RegisterOpener("selected", selected)
    .RegisterOpener("decoy", decoy)
    .RegisterOpener("unregistered", unregistered)
    .MainWindow(window => window
        .AllowOpenerUrlWith("selected", fixture.AllowedOrigin, includeDescendants: true)
        .DenyOpenerUrlWith("selected", fixture.DeniedUrl)
        .AllowOpenerUrlWith("unregistered", fixture.AllowedUrl)
        .AllowOpenerPathWith("selected", Path.GetDirectoryName(fixture.AllowedFile)!, includeDescendants: true)
        .AllowOpenerPathWith("unregistered", fixture.PrivateFile)
        .DenyOpenerPathWith("selected", fixture.DeniedFile))
    .Window("peer", window => window.Navigate("/?peer"))
    .CaptureFrontendErrors()
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 35, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: named Opener fixture pages completed policy assertions");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("both named Opener fixture pages");
app.Run();
return Environment.ExitCode;

internal sealed record Fixture(string Id, string Rid, string Scheme, string PrivateExtension, string AllowedOrigin,
    string AllowedUrl, string DeniedUrl, string AllowedFile, string DeniedFile, string PrivateFile)
{
    internal static string ImageName(string role, string id) => $"SharpiteOpener-{role}-{id}.exe";
}

/// <summary>Exposes private fixture targets and records the assertions from both pages.</summary>
public static class Probe
{
    internal static string[] Requests = [];
    internal static SmokeTest Smoke = null!;
    private static int completed;

    /// <summary>Returns the private URI and path targets with their Shell availability flags.</summary>
    [JsFunction]
    public static string[] Inputs() => Requests;

    /// <summary>Reports assertions from one private fixture page.</summary>
    [JsFunction]
    public static void Finish(bool peer, string? error)
    {
        if (error is not null) { Smoke.Fail(error); return; }
        int flag = peer ? 2 : 1;
        if ((Interlocked.Or(ref completed, flag) | flag) == 3) Smoke.Pass();
    }
}

[SupportedOSPlatform("windows")]
internal static class ShellInventory
{
    private const uint NoFixups = 0x100, Protocol = 0x1000;

    internal static Inventory Read(string scheme, string privateExtension, string selected, string decoy, string unregistered)
    {
        var result = new TaskCompletionSource<Inventory>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Marshal.ThrowExceptionForHR(OleInitialize(0));
                try
                {
                    result.SetResult(new Inventory(
                        Query(".txt", protocol: false, field: 1), Query(".txt", protocol: false, field: 2),
                        Query(scheme, protocol: true, field: 2), Query(privateExtension, protocol: false, field: 2),
                        Enumerate(".txt", protocol: false, selected, decoy, unregistered),
                        Enumerate(scheme, protocol: true, selected, decoy, unregistered),
                        Enumerate(privateExtension, protocol: false, selected, decoy, unregistered)));
                }
                finally { OleUninitialize(); }
            }
            catch (Exception ex) { result.TrySetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
    }

    private static string? Query(string association, bool protocol, uint field)
    {
        uint size = 32768;
        var value = new StringBuilder((int)size);
        return AssocQueryStringW(NoFixups | (protocol ? Protocol : 0), field, association, "open", value, ref size) == 0
            ? value.ToString() : null;
    }

    private static Matches Enumerate(string association, bool protocol, string selected, string decoy, string unregistered)
    {
        Guid iid = typeof(IEnumAssocHandlers).GUID;
        int hr = protocol ? SHAssocEnumHandlersForProtocolByApplication(association, in iid, out var handlers)
            : SHAssocEnumHandlers(association, 0, out handlers);
        try
        {
            if (hr != 0 || handlers is null) return new(0, 0, 0, $"enumeration HRESULT 0x{hr:X8}");
            int chosen = 0, excluded = 0, missing = 0;
            for (int count = 0; count <= 512; count++)
            {
                hr = handlers.Next(1, out var handler, out uint fetched);
                try
                {
                    if (hr == 1 && fetched == 0 && handler is null) return new(chosen, excluded, missing, null);
                    if (hr != 0 || fetched != 1 || handler is null || count == 512)
                        return new(0, 0, 0, $"incomplete enumeration HRESULT 0x{hr:X8}");
                    int named = handler.GetName(out nint name);
                    try
                    {
                        if (named != 0 || name == 0) continue;
                        string? path = Marshal.PtrToStringUni(name);
                        if (string.Equals(path, selected, StringComparison.OrdinalIgnoreCase)) chosen++;
                        else if (string.Equals(path, decoy, StringComparison.OrdinalIgnoreCase)) excluded++;
                        else if (string.Equals(path, unregistered, StringComparison.OrdinalIgnoreCase)) missing++;
                    }
                    finally { Marshal.FreeCoTaskMem(name); }
                }
                finally { if (handler is not null) Marshal.ReleaseComObject(handler); }
            }
            return new(0, 0, 0, "enumeration exceeded the bound");
        }
        finally { if (handlers is not null) Marshal.ReleaseComObject(handlers); }
    }

    [ComImport, Guid("973810AE-9599-4B88-9E4D-6EE98C9552DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumAssocHandlers
    {
        [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out IAssocHandler? handler, out uint fetched);
    }

    [ComImport, Guid("F04061AC-1659-4A3F-A954-775AA57FC083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAssocHandler
    {
        [PreserveSig] int GetName(out nint name);
    }

    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHAssocEnumHandlers(string association, uint filter, out IEnumAssocHandlers? handlers);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHAssocEnumHandlersForProtocolByApplication(string protocol, in Guid iid, out IEnumAssocHandlers? handlers);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint field, string association, string verb, StringBuilder value, ref uint size);
}

internal sealed record Matches(int Selected, int Decoy, int Unregistered, string? Error);
internal sealed record Inventory(string? FileDefaultCommand, string? FileDefaultExecutable,
    string? ProtocolDefaultExecutable, string? PrivateDefaultExecutable, Matches File, Matches Protocol, Matches Private);
'@

Set-Content -LiteralPath "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Named opener probe</title><script type="module" src="/check.js"></script>'
Set-Content -LiteralPath "$probe/frontend/check.js" @'
import { desktop, finish, inputs } from '/sharpite/bindings.js';

const peer = location.search === '?peer';
const opener = desktop.opener;
async function forbidden(request, label) {
  try { await request(); }
  catch (error) {
    if (error.message === 'forbidden') return;
    throw error;
  }
  throw new Error(label + ' was accepted.');
}

try {
  const [url, deniedUrl, file, deniedFile, privateFile, urlAvailable, fileAvailable, privateAvailable] = await inputs();
  if (peer) {
    await forbidden(() => opener.openUrlWith(url, 'selected'), 'Ungranted peer URL request');
    await forbidden(() => opener.openPathWith(file, 'selected'), 'Ungranted peer file request');
    await forbidden(() => opener.openPathWith(privateFile, 'selected'), 'Ungranted peer private file request');
  } else {
    await forbidden(() => opener.openUrl(url), 'Default URL request under a named grant');
    await forbidden(() => opener.openPath(file), 'Default file request under a named grant');
    await forbidden(() => opener.openPath(privateFile), 'Default private file request under a named grant');
    await forbidden(() => opener.openUrlWith(deniedUrl, 'selected'), 'Excluded named URL');
    await forbidden(() => opener.openPathWith(deniedFile, 'selected'), 'Excluded named file');
    await forbidden(() => opener.openUrlWith(url, 'decoy'), 'URL request for an ungranted app');
    await forbidden(() => opener.openPathWith(file, 'decoy'), 'File request for an ungranted app');
    if (urlAvailable === 'yes') {
      if (await opener.openUrlWith(url, 'unregistered'))
        throw new Error('Named URL without an association unexpectedly dispatched.');
      if (!await opener.openUrlWith(url, 'selected'))
        throw new Error('The enumerated named URL handler did not dispatch.');
    }
    if (fileAvailable === 'yes' && !await opener.openPathWith(file, 'selected'))
      throw new Error('The enumerated named file handler did not dispatch.');
    if (privateAvailable === 'yes') {
      if (await opener.openPathWith(privateFile, 'unregistered'))
        throw new Error('Named private file without an association unexpectedly dispatched.');
      if (!await opener.openPathWith(privateFile, 'selected'))
        throw new Error('The enumerated named private file handler did not dispatch.');
    }
  }
  await finish(peer, null);
} catch (error) {
  await finish(peer, String(error?.stack ?? error));
}
'@

$buildOptions = @('-m:1', '-p:UseSharedCompilation=false', '-v:q')
if ($ArtifactsPath) {
    $buildOptions += @('--artifacts-path', "$probe/build",
        "-p:_SpGenerator=$probe/build/bin/Sharpite.Generator/release/Sharpite.Generator.dll",
        "-p:_SpRunner=$probe/build/bin/Sharpite.Cli/release/Sharpite.Cli.dll")
}
dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $published @buildOptions
$program = Join-Path $published 'WindowsNamedOpenerProbe.exe'
if ($BuildOnly) {
    Write-Output "Built the $RuntimeIdentifier named Opener fixture at $program"
    return
}

if (!(Test-Path -LiteralPath "$published/sharpite_native.dll" -PathType Leaf)) {
    throw 'Build the architecture-matched Sharpite native adapter before running this probe.'
}
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class SharpiteNamedOpenerFixtureShell
{
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
'@

$targetDirectory = Join-Path $probe 'documents'
New-Item -ItemType Directory -Path $targetDirectory | Out-Null
$allowedFile = Join-Path $targetDirectory 'report with spaces & brackets [test].txt'
$deniedFile = Join-Path $targetDirectory 'excluded report.txt'
$privateFile = Join-Path $targetDirectory "private report with spaces & brackets [test]$privateExtension"
Set-Content -LiteralPath $allowedFile, $deniedFile, $privateFile -Value 'Private named opener fixture'
$origin = "${scheme}://fixture"
$allowedUrl = "$origin/allowed/read%20me?literal=a%2Bb%25&order=two#section"
$deniedUrl = "$origin/allowed/blocked"
@{
    Id = $id; Rid = $RuntimeIdentifier; Scheme = $scheme; PrivateExtension = $privateExtension
    AllowedOrigin = "$origin/allowed"; AllowedUrl = $allowedUrl; DeniedUrl = $deniedUrl
    AllowedFile = $allowedFile; DeniedFile = $deniedFile; PrivateFile = $privateFile
} | ConvertTo-Json | Set-Content -LiteralPath "$published/fixture.json"
$images = @{}
foreach ($role in 'selected', 'decoy', 'unregistered') {
    $image = Join-Path $published "SharpiteOpener-$role-$id.exe"
    Copy-Item -LiteralPath $program -Destination $image
    $images[$role] = $image
}

function Read-Inventory([string] $phase) {
    Invoke-SharpiteSmoke $program @('--inspect', $phase) -TimeoutSeconds 22
    Get-Content -Raw -LiteralPath "$published/inventory-$phase.json" | ConvertFrom-Json
}

function Invoke-AssociationRefresh {
    # SHCNE_ASSOCCHANGED with SHCNF_FLUSH refreshes this disposable guest's Shell association cache.
    [SharpiteNamedOpenerFixtureShell]::SHChangeNotify(0x08000000, 0x1000, [IntPtr]::Zero, [IntPtr]::Zero)
}

$ownerMarker = 'SharpiteNamedOpenerFixtureOwner'
$ownedKeys = [Collections.Generic.List[object]]::new()
$registeredValues = [Collections.Generic.Dictionary[string,string]]::new()
function New-OwnedKey([Microsoft.Win32.RegistryKey] $parentKey, [string] $name) {
    if ($name -cnotmatch '^[A-Za-z0-9.-]+$' -or !$name.Contains($id, [StringComparison]::Ordinal)) {
        throw 'Refusing a registry key outside the GUID-owned fixture namespace.'
    }
    $classesRoot = 'HKEY_CURRENT_USER\Software\Classes'
    if ($parentKey.Name.StartsWith($classesRoot, [StringComparison]::OrdinalIgnoreCase)) {
        $relative = ($parentKey.Name.Substring($classesRoot.Length) + '\' + $name).TrimStart('\')
        $existing = [Microsoft.Win32.Registry]::ClassesRoot.OpenSubKey($relative)
    } else {
        $existing = $parentKey.OpenSubKey($name)
    }
    if ($existing) { $existing.Dispose(); throw "Refusing to overwrite fixture key $name." }
    $key = $parentKey.CreateSubKey($name)
    if (!$key) { throw "Could not create fixture key $name." }
    $ownedKeys.Add(@{ Parent = $parentKey; Name = $name })
    try { $key.SetValue($ownerMarker, $id) } catch { $key.Dispose(); throw }
    return $key
}

function Write-OpenCommand([Microsoft.Win32.RegistryKey] $key, [string] $image) {
    $command = $key.CreateSubKey('shell\open\command')
    try { $command.SetValue('', ('"{0}" "%1"' -f $image), [Microsoft.Win32.RegistryValueKind]::String) }
    finally { $command.Dispose() }
}

function Confirm-TxtDefault($baseline, $observed) {
    if ($baseline.FileDefaultCommand -cne $observed.FileDefaultCommand -or
        $baseline.FileDefaultExecutable -cne $observed.FileDefaultExecutable) {
        throw 'The existing .txt default association changed during the fixture.'
    }
}

function Test-FixtureMatches($matches) {
    return $matches.Selected -eq 1 -and $matches.Decoy -ge 1 -and $matches.Unregistered -eq 0 -and !$matches.Error
}

$baseline = Read-Inventory 'before'
if ($baseline.ProtocolDefaultExecutable -or $baseline.Protocol.Selected -or $baseline.Protocol.Decoy) {
    throw 'The GUID fixture protocol already has an association.'
}
$classes = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Classes', $true)
$software = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software', $true)
$applications = $null
$registered = $null
$urlAvailable = $false
$fileAvailable = $false
$privateAvailable = $false
$privateProgIds = @{}
$cleanupIssues = [Collections.Generic.List[string]]::new()
try {
    if (!$classes -or !$software) { throw 'The owning guest user registry is unavailable.' }
    $applications = $classes.OpenSubKey('Applications', $true)
    $registered = $software.OpenSubKey('RegisteredApplications', $true)
    Write-Output "INFO: existing HKCU parents Applications=$([bool]$applications), RegisteredApplications=$([bool]$registered)."
    $txtRegistration = if ($applications) { 'per-app SupportedTypes' }
        elseif ($registered) { 'per-user FileAssociations capabilities' } else { 'no writable existing parent' }
    Write-Output "INFO: .txt candidate provisioning used $txtRegistration. The .txt association was queried read-only."
    $urlRegistration = if ($registered) { 'per-user URLAssociations capabilities and a private default decoy' }
        else { 'a private default decoy only' }
    Write-Output "INFO: private URL candidate provisioning used $urlRegistration."

    $protocol = New-OwnedKey $classes $scheme
    try {
        $protocol.SetValue('', 'URL: Sharpite private named Opener probe')
        $protocol.SetValue('URL Protocol', '')
        Write-OpenCommand $protocol $images.decoy
    } finally { $protocol.Dispose() }

    foreach ($role in 'selected', 'decoy') {
        $name = "SharpiteOpener-$role-$id"
        $fileProgId = "$name.File"
        $urlProgId = "$name.Url"
        $image = $images[$role]
        $privateProgIds[$role] = "$name.PrivateFile"
        $privateType = New-OwnedKey $classes $privateProgIds[$role]
        try {
            $privateType.SetValue('', $name)
            Write-OpenCommand $privateType $image
        } finally { $privateType.Dispose() }
        if ($applications) {
            $application = New-OwnedKey $applications ([IO.Path]::GetFileName($image))
            try {
                $application.SetValue('FriendlyAppName', $name)
                $types = $application.CreateSubKey('SupportedTypes')
                try { $types.SetValue('.txt', '') } finally { $types.Dispose() }
                Write-OpenCommand $application $image
            } finally { $application.Dispose() }
        }
        if (!$registered) { continue }
        if ($registered.GetValueNames() -icontains $name) { throw "Registered application $name already exists." }
        # Advertise .txt once per app. Its capabilities entry is the fallback for a missing Applications hierarchy.
        $progIds = @(if (!$applications) { $fileProgId }; $urlProgId)
        foreach ($progId in $progIds) {
            $owned = New-OwnedKey $classes $progId
            try {
                $owned.SetValue('', $name)
                if ($progId -ceq $urlProgId) { $owned.SetValue('URL Protocol', '') }
                Write-OpenCommand $owned $image
            } finally { $owned.Dispose() }
        }
        $identity = New-OwnedKey $software $name
        try {
            $capabilities = $identity.CreateSubKey('Capabilities')
            try {
                $capabilities.SetValue('ApplicationName', $name)
                $capabilities.SetValue('ApplicationDescription', 'Disposable named Opener qualification app')
                if (!$applications) {
                    $files = $capabilities.CreateSubKey('FileAssociations')
                    try { $files.SetValue('.txt', $fileProgId) } finally { $files.Dispose() }
                }
                $urls = $capabilities.CreateSubKey('URLAssociations')
                try { $urls.SetValue($scheme, $urlProgId) } finally { $urls.Dispose() }
            } finally { $capabilities.Dispose() }
        } finally { $identity.Dispose() }
        $registration = "Software\$name\Capabilities"
        $registeredValues.Add($name, $registration)
        $registered.SetValue($name, $registration, [Microsoft.Win32.RegistryValueKind]::String)
    }
    $extension = New-OwnedKey $classes $privateExtension
    try {
        $extension.SetValue('', $privateProgIds.decoy, [Microsoft.Win32.RegistryValueKind]::String)
        $openWith = $extension.CreateSubKey('OpenWithProgIDs')
        try {
            foreach ($progId in $privateProgIds.Values) {
                $openWith.SetValue($progId, '', [Microsoft.Win32.RegistryValueKind]::String)
            }
        } finally { $openWith.Dispose() }
    } finally { $extension.Dispose() }
    Invoke-AssociationRefresh

    $observed = Read-Inventory 'registered'
    Confirm-TxtDefault $baseline $observed
    $urlAvailable = (Test-FixtureMatches $observed.Protocol) -and $observed.ProtocolDefaultExecutable -ieq $images.decoy
    $fileAvailable = (Test-FixtureMatches $observed.File) -and [bool]$baseline.FileDefaultCommand -and
        $baseline.FileDefaultExecutable -ine $images.selected -and $baseline.FileDefaultExecutable -ine $images.decoy
    $privateAvailable = (Test-FixtureMatches $observed.Private) -and $observed.PrivateDefaultExecutable -ieq $images.decoy
    if (!$urlAvailable) {
        Write-Output "UNAVAILABLE: private URL Shell associations ($($observed.Protocol | ConvertTo-Json -Compress))."
    }
    if (!$fileAvailable) {
        Write-Output "UNAVAILABLE: .txt Shell associations ($($observed.File | ConvertTo-Json -Compress))."
    }
    if (!$privateAvailable) {
        Write-Output "UNAVAILABLE: GUID-owned file extension Shell associations ($($observed.Private | ConvertTo-Json -Compress))."
    }

    $webview = @{ WEBVIEW2_USER_DATA_FOLDER = "$probe/webview" }
    $availability = @('--check', $urlAvailable.ToString(), $fileAvailable.ToString(), $privateAvailable.ToString())
    Invoke-SharpiteSmoke $program $availability -TimeoutSeconds 75 -Environment $webview
    $expected = @(
        if ($urlAvailable) { $allowedUrl }
        if ($fileAvailable) { $allowedFile }
        if ($privateAvailable) { $privateFile }
    )
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $records = @(Get-ChildItem -LiteralPath $published -File -Filter 'dispatch-*.json')
        if ($records.Count -ge $expected.Count) { break }
        Start-Sleep -Milliseconds 80
    } while ($deadline.Elapsed.TotalSeconds -lt 10)
    Start-Sleep -Milliseconds 1200
    $records = @(Get-ChildItem -LiteralPath $published -File -Filter 'dispatch-*.json')
    if ($records.Count -ne $expected.Count -or @($records | Where-Object Name -NotLike 'dispatch-selected-*').Count) {
        throw "Expected $($expected.Count) selected handler record(s) and no decoy dispatch, found $($records.Count) total."
    }
    $actual = @(
        foreach ($record in $records) {
            $arguments = Get-Content -Raw -LiteralPath $record.FullName | ConvertFrom-Json -NoEnumerate
            if ($arguments -isnot [array] -or $arguments.Count -ne 1 -or $arguments[0] -isnot [string]) {
                throw 'The named handler received something other than exactly one argument.'
            }
            $arguments[0]
        }
    )
    foreach ($target in $expected) {
        if (@($actual | Where-Object { $_ -ceq $target }).Count -ne 1) {
            throw 'The selected handler did not receive the exact fixture target.'
        }
    }
} finally {
    foreach ($entry in $registeredValues.GetEnumerator()) {
        try {
            $current = $registered.GetValue($entry.Key)
            if ($null -eq $current) { continue }
            if ($current -cne $entry.Value) { throw 'The registration no longer belongs to this fixture.' }
            $registered.DeleteValue($entry.Key, $false)
        } catch { $cleanupIssues.Add("$($entry.Key): $($_.Exception.Message)") }
    }
    for ($index = $ownedKeys.Count - 1; $index -ge 0; $index--) {
        $entry = $ownedKeys[$index]
        try {
            $key = $entry.Parent.OpenSubKey($entry.Name)
            if (!$key) { continue }
            try {
                if ($key.GetValue($ownerMarker) -cne $id -and ($key.SubKeyCount -ne 0 -or $key.ValueCount -ne 0)) {
                    throw 'The registry key no longer belongs to this fixture.'
                }
            } finally { $key.Dispose() }
            $entry.Parent.DeleteSubKeyTree($entry.Name, $false)
        } catch { $cleanupIssues.Add("$($entry.Name): $($_.Exception.Message)") }
    }
    foreach ($key in $registered, $applications, $software, $classes) {
        if ($key) { $key.Dispose() }
    }
    if ($ownedKeys.Count) {
        try {
            Invoke-AssociationRefresh
            $clean = Read-Inventory 'clean'
            Confirm-TxtDefault $baseline $clean
            if ($clean.ProtocolDefaultExecutable) { throw 'The private protocol remains registered after cleanup.' }
            if ($clean.PrivateDefaultExecutable -cne $baseline.PrivateDefaultExecutable) {
                throw 'The GUID-owned file extension remains registered after cleanup.'
            }
        } catch { $cleanupIssues.Add($_.Exception.Message) }
    }
    if ($cleanupIssues.Count) { throw ($cleanupIssues -join [Environment]::NewLine) }
}
if ($urlAvailable) { Write-Output 'PASS: selected Windows URL handler received one exact URI and the registered decoy never ran' }
if ($fileAvailable) { Write-Output 'PASS: selected Windows .txt handler received one exact path and the existing default remained selected' }
if ($privateAvailable) { Write-Output 'PASS: selected Windows GUID-owned file handler received one exact path and the fixture default never ran' }
if (!$urlAvailable -or !$fileAvailable -or !$privateAvailable) { exit 77 }
