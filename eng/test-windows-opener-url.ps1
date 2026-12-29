#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier =
        [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (!$BuildOnly -and ($env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or
    $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch'))) {
    throw 'Live protocol registration requires a disposable GitHub-hosted Windows runner.'
}

. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$primary = "sharpiteopener$id"
$secondary = "sharpiteother$id"
$registrySeparator = [char]92
$classesPath = 'Software', 'Classes' -join $registrySeparator
$shellPath = 'shell'
$openPath = $shellPath, 'open' -join $registrySeparator
$commandPath = $openPath, 'command' -join $registrySeparator
$protocolPaths = @{}
if (($classesPath.Split($registrySeparator) -join '/') -cne 'Software/Classes' -or
    ($openPath.Split($registrySeparator) -join '/') -cne 'shell/open' -or
    ($commandPath.Split($registrySeparator) -join '/') -cne 'shell/open/command') {
    throw 'The protocol fixture registry subkeys are invalid.'
}
foreach ($scheme in $primary, $secondary) {
    $protocolPaths[$scheme] = 'HKCU:', $classesPath, $scheme -join $registrySeparator
    if (($protocolPaths[$scheme].Split($registrySeparator) -join '/') -cne "HKCU:/Software/Classes/$scheme") {
        throw 'The protocol fixture path does not address the guest user Classes hierarchy.'
    }
}
$relativeUrl = '/allowed/read%20me?literal=a%2Bb%25&order=two#section'
$expectedUrl = "${primary}://hand-off$relativeUrl"
$probe = Join-Path $root "artifacts/windows-opener-url-$id"
$project = Join-Path $probe 'WindowsOpenerUrlProbe.csproj'
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Destination $project

Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Text.Json;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsWindows() ||
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
    Environment.GetEnvironmentVariable("SHARPITE_CI_RUNNER") != "github-hosted" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
    Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "ShadowNineX/Sharpite" ||
    Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") is not ("push" or "workflow_dispatch"))
    throw new PlatformNotSupportedException("The live protocol fixture requires a disposable Windows runner.");

if (args is ["--record", ..])
{
    string marker = Path.Combine(AppContext.BaseDirectory, $"dispatch-{Guid.NewGuid():N}.json");
    File.WriteAllText(marker + ".tmp", JsonSerializer.Serialize(args[1..]));
    File.Move(marker + ".tmp", marker);
    return 0;
}

if (args.Length != 5 || args[0] != RuntimeInformation.RuntimeIdentifier)
    throw new InvalidOperationException("The fixture architecture or arguments do not match.");
string origin = args[2] + "://hand-off";
Probe.Requests = [args[4], origin + "/allowed/private/file", args[3] + args[4][args[2].Length..]];
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.windowsopener." + args[1], "Windows URL opener probe")
    .CaptureFrontendErrors()
    .MainWindow(w => w.AllowOpenerUrl(origin + "/allowed", includeDescendants: true)
        .DenyOpenerUrl(origin + "/allowed/private", includeDescendants: true))
    .Window("peer", w => w.Navigate("/?peer"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 30, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: Windows URL opener grant, deny override, scheme exclusion, and ungranted peer");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("the Windows URL opener policy checks");
app.Run();
return Environment.ExitCode;

/// <summary>Provides fixture URIs and reports the result from both private windows.</summary>
public static class Probe
{
    private static int completed;
    internal static string[] Requests = [];
    internal static SmokeTest Smoke = null!;

    /// <summary>Returns the allowed URI and both excluded URI requests.</summary>
    [JsFunction]
    public static string[] Inputs() => Requests;

    /// <summary>Records the main or peer document's result.</summary>
    [JsFunction]
    public static void Finish(bool peer, string? error)
    {
        if (error is not null) { Smoke.Fail(error); return; }
        int flag = peer ? 2 : 1;
        if ((Interlocked.Or(ref completed, flag) | flag) == 3) Smoke.Pass();
    }
}
'@
Set-Content -LiteralPath "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Windows opener URL probe</title><script type="module" src="/check.js"></script>'
Set-Content -LiteralPath "$probe/frontend/check.js" @'
import { desktop, finish, inputs } from '/sharpite/bindings.js';

const peer = location.search === '?peer';

async function forbidden(url) {
  try { await desktop.opener.openUrl(url); }
  catch (error) {
    if (error.message === 'forbidden') return;
    throw error;
  }
  throw new Error('The opener accepted an excluded URI.');
}

try {
  const [allowed, denied, other] = await inputs();
  if (peer) {
    await forbidden(allowed);
  } else {
    await forbidden(denied);
    await forbidden(other);
    if (!await desktop.opener.openUrl(allowed)) throw new Error('The Windows shell rejected the fixture URI.');
  }
  await finish(peer, null);
} catch (error) {
  await finish(peer, String(error?.stack ?? error));
}
'@

$published = Join-Path $probe 'published'
dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $published -m:1 -p:UseSharedCompilation=false -v:q
$executable = Join-Path $published 'WindowsOpenerUrlProbe.exe'
if ($BuildOnly) {
    Write-Host "Built the $RuntimeIdentifier URL opener fixture at $executable"
    return
}

Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class SharpiteOpenerFixtureShell
{
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint value, string association, string verb,
        StringBuilder output, ref uint capacity);

    public static bool IsDefaultHandler(string scheme, string executable)
    {
        const uint protocol = 0x1000;
        const uint noFixups = 0x100;
        const uint handlerExecutable = 2;
        uint capacity = 32768;
        var target = new StringBuilder((int)capacity);
        return AssocQueryStringW(protocol | noFixups, handlerExecutable, scheme, "open", target, ref capacity) == 0 &&
            string.Equals(target.ToString(), executable, StringComparison.OrdinalIgnoreCase);
    }
}
'@
$ownerMarker = 'SharpiteFixtureOwner'
$created = [Collections.Generic.List[string]]::new()
$cleanupIssues = [Collections.Generic.List[string]]::new()
$classes = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($classesPath, $true)
if (!$classes) { throw 'The guest user classes registry key is unavailable.' }
try {
    foreach ($scheme in $primary, $secondary) {
        $existing = [Microsoft.Win32.Registry]::ClassesRoot.OpenSubKey($scheme)
        if ($existing) {
            $existing.Dispose()
            throw "Refusing to overwrite an existing protocol registration for $scheme."
        }
        $newKey = New-Item -Path $protocolPaths[$scheme]
        $created.Add($scheme)
        $newKey.Dispose()
        $key = $classes.OpenSubKey($scheme, $true)
        if (!$key) { throw "The fixture registration for $scheme could not be opened." }
        try {
            $key.SetValue($ownerMarker, $id)
            $key.SetValue('', 'URL: Sharpite disposable opener fixture')
            $key.SetValue('URL Protocol', '')
            $command = $key.CreateSubKey($commandPath)
            try { $command.SetValue('', ('"{0}" --record "%1"' -f $executable)) }
            finally { $command.Dispose() }
        } finally { $key.Dispose() }
    }
    # SHCNE_ASSOCCHANGED with SHCNF_IDLIST refreshes only the disposable guest shell's cache.
    [SharpiteOpenerFixtureShell]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
    foreach ($scheme in $created) {
        if (![SharpiteOpenerFixtureShell]::IsDefaultHandler($scheme, $executable)) {
            throw "The guest shell did not resolve $scheme to the fixture handler."
        }
    }
    Invoke-SharpiteSmoke $executable @($RuntimeIdentifier, $id, $primary, $secondary, $expectedUrl) -Environment @{
        WEBVIEW2_USER_DATA_FOLDER = "$probe/webview"
    }

    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $records = @(Get-ChildItem -LiteralPath $published -File -Filter 'dispatch-*.json')
        if ($records.Count) { break }
        Start-Sleep -Milliseconds 80
    } while ($deadline.Elapsed.TotalSeconds -lt 10)
    if ($records.Count) {
        Start-Sleep -Milliseconds 250
        $records = @(Get-ChildItem -LiteralPath $published -File -Filter 'dispatch-*.json')
    }
    if ($records.Count -ne 1) { throw "Expected one URI handoff, but found $($records.Count)." }
    $record = Get-Content -Raw -LiteralPath $records[0].FullName | ConvertFrom-Json -NoEnumerate
    if ($record -isnot [array] -or $record.Count -ne 1 -or $record[0] -cne $expectedUrl) {
        throw 'The fixture handler did not receive the exact URI as one argument.'
    }
    Write-Host 'PASS: the private protocol handler received exactly one URI with its escapes, query, and fragment'
} finally {
    try {
        foreach ($scheme in $created) {
            try {
                $key = $classes.OpenSubKey($scheme, $true)
                if (!$key) { continue }
                try {
                    if ($key.GetValue($ownerMarker) -ceq $id) {
                        $key.DeleteSubKey($commandPath, $false)
                        $key.DeleteSubKey($openPath, $false)
                        $key.DeleteSubKey($shellPath, $false)
                    } elseif ($key.SubKeyCount -ne 0 -or $key.ValueCount -ne 0) {
                        throw 'The key is no longer owned by this fixture.'
                    }
                } finally { $key.Dispose() }
                $classes.DeleteSubKey($scheme, $false)
            } catch {
                $cleanupIssues.Add("$scheme - $($_.Exception.Message)")
            }
        }
    } finally {
        $classes.Dispose()
        if ($created.Count) {
            [SharpiteOpenerFixtureShell]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
        }
    }
    if ($cleanupIssues.Count) { throw ($cleanupIssues -join [Environment]::NewLine) }
}
