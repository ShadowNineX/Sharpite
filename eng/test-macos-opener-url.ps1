#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [ValidateSet('osx-x64', 'osx-arm64')] [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$hostRid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if (!$RuntimeIdentifier) { $RuntimeIdentifier = $hostRid }
if ($RuntimeIdentifier -cnotin 'osx-x64', 'osx-arm64') { throw 'Select an osx-x64 or osx-arm64 fixture build.' }
if (!$BuildOnly -and (!$IsMacOS -or $RuntimeIdentifier -cne $hostRid -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:SHARPITE_CI_RUNNER -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'macOS' -or $env:GITHUB_REPOSITORY -cne 'ShadowNineX/Sharpite' -or
    $env:GITHUB_EVENT_NAME -cnotin 'push', 'workflow_dispatch')) {
    throw 'The live LaunchServices fixture requires a disposable owning GitHub-hosted macOS runner.'
}

$root = Split-Path $PSScriptRoot -Parent
$id = [Guid]::NewGuid().ToString('N')
$primary = "sharpiteopener$id"
$secondary = "sharpiteother$id"
$bundleId = "org.sharpite.probe.macopener.$id"
$probe = Join-Path $root "artifacts/macos-opener-url-$id"
$project = Join-Path $probe 'MacOpenerUrlProbe.csproj'
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item -LiteralPath "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" -Destination $project

Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (!OperatingSystem.IsMacOS() ||
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
    Environment.GetEnvironmentVariable("SHARPITE_CI_RUNNER") != "github-hosted" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "macOS" ||
    Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "ShadowNineX/Sharpite" ||
    Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") is not ("push" or "workflow_dispatch"))
    throw new PlatformNotSupportedException("The live protocol fixture requires a disposable macOS runner.");
if (args.Length != 3 || args[0] != RuntimeInformation.RuntimeIdentifier ||
    !Guid.TryParseExact(args[1], "N", out var id))
    throw new InvalidOperationException("The fixture architecture or arguments do not match.");
string nonce = id.ToString("N");
string primary = "sharpiteopener" + nonce;
string secondary = "sharpiteother" + nonce;
string bundleId = "org.sharpite.probe.macopener." + nonce;
string origin = primary + "://hand-off";
const string Relative = "/allowed/read%20me?literal=a%2Bb%25&order=two#section";
Probe.Requests = [origin + Relative, origin + "/allowed/private/file", secondary + "://hand-off" + Relative];
File.WriteAllText(args[2], Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

using var app = SharpiteApp.CreateBuilder(args)
    .Identity(bundleId, "macOS URL opener probe")
    .DeepLink(primary).DeepLink(secondary)
    .CaptureFrontendErrors()
    .MainWindow(w => w.AllowOpenerUrl(origin + "/allowed", includeDescendants: true)
        .DenyOpenerUrl(origin + "/allowed/private", includeDescendants: true))
    .Window("peer", w => w.Navigate("/?peer"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 25, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: macOS scoped Opener and one exact AppKit URL handoff");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.DeepLinkOpened += Probe.Receive;
app.WindowReady += window =>
{
    if (window.Name != "main" || !smoke.Begin("owned default handlers and the scoped AppKit URL handoff")) return;
    try
    {
        if (app.GetInitialDeepLinks().Length != 0) throw new InvalidOperationException("Unexpected startup URL.");
        MacWorkspace.VerifyDefaults(bundleId, Probe.Requests);
        Console.WriteLine("Verified both LaunchServices defaults resolve to the fixture bundle.");
        Probe.HandlersVerified.TrySetResult();
    }
    catch (Exception error) { smoke.Fail(error.ToString()); }
};
app.Run();
return Environment.ExitCode;

/// <summary>Provides fixture URIs and observes the application delegate callback.</summary>
public static class Probe
{
    internal static string[] Requests = [];
    internal static SmokeTest Smoke = null!;
    internal static readonly TaskCompletionSource HandlersVerified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource PeerDenied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource Handoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int received;

    internal static void Receive(string url)
    {
        if (Interlocked.Increment(ref received) != 1 || !string.Equals(url, Requests[0], StringComparison.Ordinal))
        {
            Smoke.Fail($"AppKit delivered an unexpected or duplicate URL: {url}");
            return;
        }
        Console.WriteLine($"AppKit delegate received {url}");
        Handoff.TrySetResult();
    }

    /// <summary>Returns the input URIs after default ownership is verified.</summary>
    [JsFunction]
    public static async Task<string[]> Inputs(CancellationToken cancellationToken)
    {
        await HandlersVerified.Task.WaitAsync(cancellationToken);
        return Requests;
    }

    /// <summary>Records that the ungranted peer was denied.</summary>
    [JsFunction] public static void ConfirmPeerDenied() => PeerDenied.TrySetResult();

    /// <summary>Waits for the separate ungranted peer to verify its denial.</summary>
    [JsFunction] public static Task WaitForPeer(CancellationToken cancellationToken) =>
        PeerDenied.Task.WaitAsync(cancellationToken);

    /// <summary>Waits for one exact callback and checks for duplicate deliveries.</summary>
    [JsFunction]
    public static async Task VerifyHandoff(CancellationToken cancellationToken)
    {
        await Handoff.Task.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
        await Task.Delay(350, cancellationToken);
        if (Volatile.Read(ref received) != 1) throw new InvalidOperationException("Expected one AppKit URL callback.");
    }

    /// <summary>Reports the combined result of the main and peer checks.</summary>
    [JsFunction]
    public static void Finish(string? error)
    {
        if (error is null && PeerDenied.Task.IsCompletedSuccessfully && Volatile.Read(ref received) == 1) Smoke.Pass();
        else Smoke.Fail(error ?? "The fixture did not complete both the peer and handoff checks.");
    }
}

internal static partial class MacWorkspace
{
    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";

    internal static void VerifyDefaults(string expectedId, string[] addresses)
    {
        nint bundle = Send(Class("NSBundle"), "mainBundle");
        string? actualId = ReadString(Send(bundle, "bundleIdentifier"));
        string? expectedPath = CanonicalPath(Send(bundle, "bundleURL"));
        if (actualId != expectedId || string.IsNullOrEmpty(expectedPath))
            throw new InvalidOperationException("The running process is not the unique fixture bundle.");
        nint workspace = Send(Class("NSWorkspace"), "sharedWorkspace");
        foreach (string address in addresses)
        {
            nint url = SendArgument(Class("NSURL"), Selector("URLWithString:"), MakeString(Class("NSString"),
                Selector("stringWithUTF8String:"), address));
            if (url == 0) throw new InvalidOperationException($"Could not create fixture URL {address}.");
            string? actualPath = CanonicalPath(SendArgument(workspace, Selector("URLForApplicationToOpenURL:"), url));
            if (!string.Equals(actualPath, expectedPath, StringComparison.Ordinal))
                throw new InvalidOperationException($"LaunchServices does not default to the fixture for {address}. Found {actualPath ?? "none"}.");
        }
    }

    private static string? CanonicalPath(nint url) =>
        ReadString(Send(Send(url, "URLByResolvingSymlinksInPath"), "path"));
    private static string? ReadString(nint text) => Marshal.PtrToStringUTF8(Send(text, "UTF8String"));
    private static nint Send(nint target, string selector) => SendPointer(target, Selector(selector));

    [LibraryImport(ObjectiveC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);
    [LibraryImport(ObjectiveC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint SendPointer(nint target, nint selector);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint SendArgument(nint target, nint selector, nint argument);
    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint MakeString(nint target, nint selector, string value);
}
'@
Set-Content -LiteralPath "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>macOS opener URL probe</title><script type="module" src="/check.js"></script>'
Set-Content -LiteralPath "$probe/frontend/check.js" @'
import { desktop, inputs, confirmPeerDenied, waitForPeer, verifyHandoff, finish } from '/sharpite/bindings.js';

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
  if (location.search === '?peer') {
    await forbidden(allowed);
    await confirmPeerDenied();
  } else {
    await waitForPeer();
    await forbidden(denied);
    await forbidden(other);
    if (!await desktop.opener.openUrl(allowed)) throw new Error('LaunchServices rejected the fixture URI.');
    await verifyHandoff();
    await finish(null);
  }
} catch (error) {
  await finish(String(error?.stack ?? error));
}
'@

$published = Join-Path $probe 'published'
dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $published -m:1 -p:AllowUnsafeBlocks=true -p:UseSharedCompilation=false -v:q
if ($BuildOnly) { $published; return }
$bundle = Join-Path $probe 'Sharpite URL Opener Fixture.app'
$manifest = Join-Path $probe 'app.json'
@{
    identifier = $bundleId
    name = 'Sharpite URL Opener Fixture'
    executable = 'MacOpenerUrlProbe'
    version = '1.0.0'
    schemes = @($primary, $secondary)
} | ConvertTo-Json | Set-Content -LiteralPath $manifest

$preflight = Join-Path $probe 'check-scheme-availability.swift'
Set-Content -LiteralPath $preflight @'
import AppKit

for scheme in CommandLine.arguments.dropFirst() {
    let url = URL(string: "\(scheme)://hand-off/allowed")!
    guard NSWorkspace.shared.urlForApplication(toOpen: url) == nil,
          NSWorkspace.shared.urlsForApplications(toOpen: url).isEmpty else {
        FileHandle.standardError.write(Data("Refusing to register an existing scheme: \(scheme)\n".utf8))
        exit(1)
    }
}
'@
/usr/bin/xcrun swift $preflight $primary $secondary

$cli = Join-Path $root 'src/Sharpite.Cli/bin/Release/net11.0/Sharpite.Cli.dll'
dotnet $cli bundle app --input $published --manifest $manifest --output $bundle

$stdout = Join-Path $probe 'fixture.stdout'
$stderr = Join-Path $probe 'fixture.stderr'
$processFile = Join-Path $probe 'fixture.pid'
$start = [Diagnostics.ProcessStartInfo]::new('/usr/bin/open')
$start.UseShellExecute = $false
foreach ($arg in @('-n', '-W', '-a', $bundle, '--stdout', $stdout, '--stderr', $stderr,
    '--args', $RuntimeIdentifier, $id, $processFile)) { $start.ArgumentList.Add($arg) }
$launcher = [Diagnostics.Process]::Start($start)
try {
    if (!$launcher.WaitForExit(65000)) {
        $launcher.Kill()
        if (Test-Path -LiteralPath $processFile) {
            $fixturePid = 0
            if ([int]::TryParse((Get-Content -Raw -LiteralPath $processFile), [ref]$fixturePid)) {
                $fixture = Get-Process -Id $fixturePid -ErrorAction SilentlyContinue
                if ($fixture -and $fixture.Path -ceq "$bundle/Contents/MacOS/MacOpenerUrlProbe") { $fixture.Kill() }
            }
        }
        throw 'Timed out waiting for the private macOS Opener fixture.'
    }
    $output = @(Get-Content -LiteralPath $stdout -ErrorAction SilentlyContinue)
    $output | Write-Host
    Get-Content -LiteralPath $stderr -ErrorAction SilentlyContinue | Write-Host
    if ($launcher.ExitCode -ne 0 -or $output -cnotcontains 'PASS: macOS scoped Opener and one exact AppKit URL handoff') {
        throw "The macOS Opener fixture failed. Logs are in $probe."
    }
} finally { $launcher.Dispose() }
