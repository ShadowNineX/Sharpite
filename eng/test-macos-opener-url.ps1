#Requires -Version 7.3
param(
    [switch] $BuildOnly,
    [switch] $Named,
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
$extension = "sp$id"
$typeId = "$bundleId.$extension"
$probe = Join-Path $root "artifacts/macos-opener-url-$id"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
if ($IsMacOS) {
    Push-Location $probe
    try { $probe = /bin/pwd -P } finally { Pop-Location }
}
$project = Join-Path $probe 'MacOpenerUrlProbe.csproj'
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
if (args.Length is not (3 or 4) || args[0] != RuntimeInformation.RuntimeIdentifier ||
    (args.Length == 4 && args[3] is not ("--named" or "--recorder")) ||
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

NamedProbe? named = args.Length == 4 ? new(Path.GetDirectoryName(args[2])!, nonce, bundleId, origin) : null;
if (args.Length == 4 && args[3] == "--recorder")
    return named!.RunRecorder(args, primary, secondary);
Probe.Named = named;
var builder = SharpiteApp.CreateBuilder(args)
    .Identity(bundleId, "macOS URL opener probe")
    .DeepLink(primary).DeepLink(secondary)
    .CaptureFrontendErrors()
    .MainWindow(w =>
    {
        w.AllowOpenerUrl(origin + "/allowed", includeDescendants: true)
            .DenyOpenerUrl(origin + "/allowed/private", includeDescendants: true);
        named?.Grant(w);
    })
    .Window("peer", w => w.Navigate("/?peer"));
if (named is not null)
    builder.HandleFileExtension(named.Extension).RegisterOpener("recorder", named.RecorderBundle)
        .RegisterOpener("ungranted", named.RecorderBundle);
using var app = builder.Build();
Probe.App = app;
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, named is null ? 25 : 105, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: macOS scoped Opener and one exact AppKit URL handoff");
        if (named is not null)
            Console.WriteLine("PASS: macOS named Opener exact AppKit file and URI completion and delivery");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.DeepLinkOpened += Probe.Receive;
if (named is not null) app.FileOpened += path => smoke.Fail($"Default app unexpectedly received file: {path}");
app.WindowReady += window =>
{
    if (window.Name != "main" || !smoke.Begin("owned default handlers and the scoped AppKit URL handoff")) return;
    try
    {
        if (app.GetInitialDeepLinks().Length != 0 || app.GetInitialFiles().Length != 0)
            throw new InvalidOperationException("Unexpected startup URL or file.");
        MacWorkspace.VerifyDefaults(bundleId, Probe.Requests, named?.AllowedFile);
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
    internal static SharpiteApp App = null!;
    internal static NamedProbe? Named;
    internal static readonly TaskCompletionSource HandlersVerified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource PeerDenied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource Handoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int received;
    private static bool namedVerified;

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
        Named?.SignalDefaultVerified();
    }

    /// <summary>Returns named request inputs after the separate recorder and defaults are verified.</summary>
    [JsFunction]
    public static async Task<string[]> NamedInputs(bool peer, CancellationToken cancellationToken)
    {
        if (Named is not { } named) return [];
        if (!peer)
        {
            Smoke.WaitingFor("the selected AppKit recorder and default handlers");
            await named.WaitForRecorder(cancellationToken);
            await VerifyNamedDefaults(named, cancellationToken);
            Smoke.WaitingFor("AppKit named completion and exact recorder receipts");
        }
        return [named.AllowedFile, named.DeniedFile, named.AllowedUrl, named.DeniedUrl];
    }

    /// <summary>Checks exact file and URI receipts and rechecks default ownership.</summary>
    [JsFunction]
    public static async Task VerifyNamedHandoff(CancellationToken cancellationToken)
    {
        var named = Named ?? throw new InvalidOperationException("The named fixture is disabled.");
        await named.VerifyReceipts(cancellationToken);
        await VerifyNamedDefaults(named, cancellationToken);
        namedVerified = true;
    }

    private static Task VerifyNamedDefaults(NamedProbe named, CancellationToken cancellationToken)
    {
        var verified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Dispatch(() =>
        {
            try
            {
                MacWorkspace.VerifyDefaults(named.DefaultId, [.. Requests, named.AllowedUrl], named.AllowedFile);
                verified.TrySetResult();
            }
            catch (Exception error) { verified.TrySetException(error); }
        });
        return verified.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Reports the combined result of the main and peer checks.</summary>
    [JsFunction]
    public static void Finish(string? error)
    {
        if (error is null && PeerDenied.Task.IsCompletedSuccessfully && Volatile.Read(ref received) == 1 &&
            (Named is null || namedVerified)) Smoke.Pass();
        else Smoke.Fail(error ?? "The fixture did not complete both the peer and handoff checks.");
    }
}

internal sealed class NamedProbe(string root, string nonce, string defaultId, string origin)
{
    private const string RecorderName = "Sharpite Named Opener Recorder";
    internal string DefaultId => defaultId;
    internal string Extension => "sp" + nonce;
    internal string RecorderBundle => Path.Combine(root, RecorderName + ".app");
    private string Files => Path.Combine(root, "named-files");
    internal string AllowedFile => Path.Combine(Files, $"Named #file + percent%.{Extension}");
    internal string DeniedFile => Path.Combine(Files, $"Denied.{Extension}");
    internal string AllowedUrl => origin + "/named/read%20me?literal=b%2Bc%25&order=two#chosen";
    internal string DeniedUrl => origin + "/named/private/file";
    private string Ready => Path.Combine(root, "recorder.ready");
    private string Stop => Path.Combine(root, "recorder.stop");
    private string FileReceipt => Path.Combine(root, "recorder.file");
    private string UrlReceipt => Path.Combine(root, "recorder.url");

    internal void Grant(WindowOptions window) => window
        .AllowOpenerPathWith("recorder", Files, includeDescendants: true)
        .DenyOpenerPathWith("recorder", DeniedFile)
        .AllowOpenerUrlWith("recorder", origin + "/named", includeDescendants: true)
        .DenyOpenerUrlWith("recorder", origin + "/named/private", includeDescendants: true);

    internal void SignalDefaultVerified() => File.WriteAllText(Path.Combine(root, "default.verified"), "verified");

    internal Task WaitForRecorder(CancellationToken token) =>
        WaitFor(() => File.Exists(Ready), "selected recorder readiness", 35, token);

    internal async Task VerifyReceipts(CancellationToken token)
    {
        await WaitFor(() => File.Exists(FileReceipt) && File.Exists(UrlReceipt), "both recorder callbacks", 12, token);
        VerifyExactReceipts();
    }

    private void VerifyExactReceipts()
    {
        if (!File.ReadAllLines(FileReceipt).SequenceEqual([AllowedFile], StringComparer.Ordinal) ||
            !File.ReadAllLines(UrlReceipt).SequenceEqual([AllowedUrl], StringComparer.Ordinal))
            throw new InvalidOperationException("The selected app did not receive exactly one allowed file and one allowed URI.");
    }

    internal int RunRecorder(string[] args, string primary, string secondary)
    {
        using var app = SharpiteApp.CreateBuilder(args).Identity(defaultId + ".recorder", RecorderName)
            .DeepLink(primary).DeepLink(secondary).HandleFileExtension(Extension)
            .MainWindow(w => w.Navigate("/?recorder")).Build();
        Environment.ExitCode = 1;
        using var smoke = new SmokeTest(TimeProvider.System, 115, error =>
        {
            if (error is null)
            {
                Environment.ExitCode = 0;
                Console.WriteLine("PASS: selected macOS recorder received only the exact named file and URI");
            }
            else Console.Error.WriteLine(error);
            app.Quit();
        });
        app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
        app.FileOpened += file => Record(FileReceipt, file, AllowedFile);
        app.DeepLinkOpened += url => Record(UrlReceipt, url, AllowedUrl);
        app.WindowReady += async window =>
        {
            if (window.Name != "main" || !smoke.Begin("selected recorder completion")) return;
            try
            {
                string actualBundle = MacWorkspace.VerifyBundle(defaultId + ".recorder");
                if (actualBundle != RecorderBundle) throw new InvalidOperationException("Invalid recorder bundle path.");
                if (app.GetInitialFiles().Length != 0 || app.GetInitialDeepLinks().Length != 0)
                    throw new InvalidOperationException("The selected recorder had unsolicited startup inputs.");
                File.WriteAllText(Ready, "ready");
                await WaitFor(() => File.Exists(Stop), "controller confirmation", 110, CancellationToken.None);
                await Task.Delay(350);
                VerifyExactReceipts();
                smoke.Pass();
            }
            catch (Exception error) { smoke.Fail(error.ToString()); }
        };
        app.Run();
        return Environment.ExitCode;

        void Record(string receipt, string actual, string expected)
        {
            if (!string.Equals(actual, expected, StringComparison.Ordinal) || File.Exists(receipt))
            {
                smoke.Fail($"Selected recorder received an unexpected or duplicate target: {actual}");
                return;
            }
            // Write the complete value before publishing a pollable receipt.
            string staging = receipt + ".writing";
            File.WriteAllLines(staging, [actual]);
            File.Move(staging, receipt);
            Console.WriteLine($"Selected AppKit recorder received {actual}");
        }
    }

    private static async Task WaitFor(Func<bool> ready, string condition, int seconds, CancellationToken cancellationToken)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (!ready())
        {
            if (TimeProvider.System.GetElapsedTime(start) >= TimeSpan.FromSeconds(seconds))
                throw new TimeoutException($"Timed out waiting for {condition}.");
            await Task.Delay(75, cancellationToken);
        }
    }
}

internal static partial class MacWorkspace
{
    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";

    internal static string VerifyBundle(string expectedId)
    {
        nint bundle = Send(Class("NSBundle"), "mainBundle");
        string? actualId = ReadString(Send(bundle, "bundleIdentifier"));
        string? expectedPath = CanonicalPath(Send(bundle, "bundleURL"));
        if (actualId != expectedId || string.IsNullOrEmpty(expectedPath))
            throw new InvalidOperationException("The running process is not the unique fixture bundle.");
        return expectedPath;
    }

    internal static void VerifyDefaults(string expectedId, string[] addresses, string? file)
    {
        string expectedPath = VerifyBundle(expectedId);
        nint workspace = Send(Class("NSWorkspace"), "sharedWorkspace");
        foreach (string address in addresses)
            Verify(address, "URLWithString:");
        if (file is not null) Verify(file, "fileURLWithPath:");

        void Verify(string input, string creationSelector)
        {
            nint url = SendArgument(Class("NSURL"), Selector(creationSelector), MakeString(Class("NSString"),
                Selector("stringWithUTF8String:"), input));
            if (url == 0) throw new InvalidOperationException($"Could not create fixture URL for {input}.");
            string? actualPath = CanonicalPath(SendArgument(workspace, Selector("URLForApplicationToOpenURL:"), url));
            if (!string.Equals(actualPath, expectedPath, StringComparison.Ordinal))
                throw new InvalidOperationException($"LaunchServices does not default to the fixture for {input}. Found {actualPath ?? "none"}.");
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
import { desktop, inputs, confirmPeerDenied, waitForPeer, verifyHandoff,
  namedInputs, verifyNamedHandoff, finish } from '/sharpite/bindings.js';

async function forbidden(request) {
  try { await request; }
  catch (error) {
    if (error.message === 'forbidden') return;
    throw error;
  }
  throw new Error('The opener accepted an excluded target.');
}

if (location.search !== '?recorder') {
  const { opener } = desktop;
  try {
    const [allowed, denied, other] = await inputs();
    if (location.search === '?peer') {
      await forbidden(opener.openUrl(allowed));
      const [namedFile, , namedUrl] = await namedInputs(true);
      if (namedFile) {
        await forbidden(opener.openPathWith(namedFile, 'recorder'));
        await forbidden(opener.openUrlWith(namedUrl, 'recorder'));
      }
      await confirmPeerDenied();
    } else {
      await waitForPeer();
      await forbidden(opener.openUrl(denied));
      await forbidden(opener.openUrl(other));
      if (!await opener.openUrl(allowed)) throw new Error('LaunchServices rejected the fixture URI.');
      await verifyHandoff();
      const [namedFile, deniedFile, namedUrl, deniedUrl] = await namedInputs(false);
      if (namedFile) {
        await forbidden(opener.openPathWith(deniedFile, 'recorder'));
        await forbidden(opener.openUrlWith(deniedUrl, 'recorder'));
        await forbidden(opener.openUrlWith(other, 'recorder'));
        await forbidden(opener.openPathWith(namedFile, 'ungranted'));
        await forbidden(opener.openUrlWith(namedUrl, 'ungranted'));
        if (!await opener.openPathWith(namedFile, 'recorder'))
          throw new Error('AppKit did not report named file completion for the selected bundle.');
        if (!await opener.openUrlWith(namedUrl, 'recorder'))
          throw new Error('AppKit did not report named URI completion for the selected bundle.');
        await verifyNamedHandoff();
      }
      await finish(null);
    }
  } catch (error) {
    await finish(String(error?.stack ?? error));
  }
}
'@

$published = Join-Path $probe 'published'
dotnet publish $project -c Release -r $RuntimeIdentifier --self-contained true -o $published -m:1 -p:AllowUnsafeBlocks=true -p:UseSharedCompilation=false -v:q
$bundle = Join-Path $probe 'Sharpite URL Opener Fixture.app'
$manifest = Join-Path $probe 'app.json'
$defaultMetadata = @{
    identifier = $bundleId
    name = 'Sharpite URL Opener Fixture'
    executable = 'MacOpenerUrlProbe'
    version = '1.0.0'
    schemes = @($primary, $secondary)
}
$recorderBundle = Join-Path $probe 'Sharpite Named Opener Recorder.app'
$recorderManifest = Join-Path $probe 'recorder.json'
if ($Named) {
    # One app owns the unique document type. The recorder is explicitly selectable as an alternate.
    # URI roles differ and runtime readback must still confirm the default before and after the named opens.
    $defaultMetadata.Remove('schemes')
    $defaultMetadata.infoPlist = 'default-url-types.plist'
    $defaultMetadata.fileAssociations = @(@{
        name = 'Named Opener Fixture File'
        mimeType = "application/vnd.sharpite.$id"
        extensions = @($extension)
        typeIdentifier = $typeId
        role = 'Editor'
    })
    Set-Content -LiteralPath "$probe/default-url-types.plist" @"
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleURLTypes</key><array><dict>
  <key>CFBundleURLName</key><string>$bundleId</string>
  <key>CFBundleTypeRole</key><string>Editor</string>
  <key>CFBundleURLSchemes</key><array><string>$primary</string><string>$secondary</string></array>
</dict></array>
</dict></plist>
"@
    Set-Content -LiteralPath "$probe/recorder-types.plist" @"
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>LSUIElement</key><true/>
<key>CFBundleDocumentTypes</key><array><dict>
  <key>CFBundleTypeName</key><string>Named Opener Fixture File</string>
  <key>CFBundleTypeRole</key><string>Viewer</string>
  <key>LSHandlerRank</key><string>Alternate</string>
  <key>LSItemContentTypes</key><array><string>$typeId</string></array>
</dict></array>
</dict></plist>
"@
    @{
        identifier = "$bundleId.recorder"
        name = 'Sharpite Named Opener Recorder'
        executable = 'MacOpenerUrlProbe'
        version = '1.0.0'
        schemes = @($primary)
        infoPlist = 'recorder-types.plist'
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $recorderManifest
}
$defaultMetadata | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifest
if ($BuildOnly) { $published; return }

$preflight = Join-Path $probe 'check-scheme-availability.swift'
Set-Content -LiteralPath $preflight @'
import AppKit
import UniformTypeIdentifiers

let extensionToCheck = CommandLine.arguments[1]
if extensionToCheck != "-", let type = UTType(filenameExtension: extensionToCheck), !type.isDynamic {
    FileHandle.standardError.write(Data("Refusing to register an existing file type: \(extensionToCheck)\n".utf8))
    exit(1)
}
for scheme in CommandLine.arguments.dropFirst(2) {
    let url = URL(string: "\(scheme)://hand-off/allowed")!
    guard NSWorkspace.shared.urlForApplication(toOpen: url) == nil,
          NSWorkspace.shared.urlsForApplications(toOpen: url).isEmpty else {
        FileHandle.standardError.write(Data("Refusing to register an existing scheme: \(scheme)\n".utf8))
        exit(1)
    }
}
'@
$extensionCheck = if ($Named) { $extension } else { '-' }
/usr/bin/xcrun swift $preflight $extensionCheck $primary $secondary

$cli = Join-Path $root 'src/Sharpite.Cli/bin/Release/net11.0/Sharpite.Cli.dll'
dotnet $cli bundle app --input $published --manifest $manifest --output $bundle
if ($Named) {
    dotnet $cli bundle app --input $published --manifest $recorderManifest --output $recorderBundle
    /usr/bin/plutil -lint "$bundle/Contents/Info.plist" "$recorderBundle/Contents/Info.plist"
    New-Item -ItemType Directory -Path "$probe/named-files" | Out-Null
    Set-Content -LiteralPath "$probe/named-files/Named #file + percent%.$extension" 'Named fixture file'
    Set-Content -LiteralPath "$probe/named-files/Denied.$extension" 'Excluded fixture file'
}

function Start-Fixture([string] $appBundle, [string] $name, [string] $mode) {
    $start = [Diagnostics.ProcessStartInfo]::new('/usr/bin/open')
    $start.UseShellExecute = $false
    $stdout = Join-Path $probe "$name.stdout"
    $stderr = Join-Path $probe "$name.stderr"
    $processFile = Join-Path $probe "$name.pid"
    foreach ($arg in @('-n', '-W', '-a', $appBundle, '--stdout', $stdout, '--stderr', $stderr,
        '--args', $RuntimeIdentifier, $id, $processFile)) { $start.ArgumentList.Add($arg) }
    if ($mode) { $start.ArgumentList.Add($mode) }
    @{
        Launcher = [Diagnostics.Process]::Start($start)
        Executable = "$appBundle/Contents/MacOS/MacOpenerUrlProbe"
        PidFile = $processFile
        Out = $stdout
        Err = $stderr
    }
}

function Read-FixtureOutput($instance) {
    $output = @(Get-Content -LiteralPath $instance.Out -ErrorAction SilentlyContinue)
    $output | Write-Host
    Get-Content -LiteralPath $instance.Err -ErrorAction SilentlyContinue | Write-Host
    $output
}

function Stop-Fixture($instance) {
    if (!$instance) { return }
    try {
        if (!$instance.Launcher.HasExited) {
            if (Test-Path -LiteralPath $instance.PidFile) {
                $fixturePid = 0
                if ([int]::TryParse((Get-Content -Raw -LiteralPath $instance.PidFile), [ref]$fixturePid)) {
                    $fixture = Get-Process -Id $fixturePid -ErrorAction SilentlyContinue
                    if ($fixture -and $fixture.Path -ceq $instance.Executable -and !$fixture.HasExited) { $fixture.Kill() }
                }
            }
            if (!$instance.Launcher.WaitForExit(2000)) { $instance.Launcher.Kill() }
        }
    } finally { $instance.Launcher.Dispose() }
}

$mode = if ($Named) { '--named' } else { '' }
$defaultApp = Start-Fixture $bundle 'fixture' $mode
$recorderApp = $null
try {
    if ($Named) {
        # Verify the original default handoff before allowing the second app to register.
        $wait = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath "$probe/default.verified")) {
            if ($defaultApp.Launcher.HasExited -or $wait.Elapsed.TotalSeconds -ge 60) {
                Read-FixtureOutput $defaultApp | Out-Null
                throw "The default macOS Opener handoff did not complete before recorder startup. Logs are in $probe."
            }
            Start-Sleep -Milliseconds 100
        }
        $recorderApp = Start-Fixture $recorderBundle 'recorder' '--recorder'
    }
    $timeout = if ($Named) { 110000 } else { 65000 }
    $defaultExited = $defaultApp.Launcher.WaitForExit($timeout)
    $output = @(Read-FixtureOutput $defaultApp)
    if (!$defaultExited -or $defaultApp.Launcher.ExitCode -ne 0 -or
        $output -cnotcontains 'PASS: macOS scoped Opener and one exact AppKit URL handoff') {
        throw "The macOS Opener fixture failed. Logs are in $probe."
    }
    if ($Named) {
        if ($output -cnotcontains 'PASS: macOS named Opener exact AppKit file and URI completion and delivery') {
            throw "AppKit named completion was not observed. Logs are in $probe."
        }
        Set-Content -LiteralPath "$probe/recorder.stop" 'complete'
        $recorderExited = $recorderApp.Launcher.WaitForExit(8000)
        $receipts = @(Read-FixtureOutput $recorderApp)
        if (!$recorderExited -or $recorderApp.Launcher.ExitCode -ne 0 -or
            $receipts -cnotcontains 'PASS: selected macOS recorder received only the exact named file and URI') {
            throw "The selected recorder did not verify both exact receipts. Logs are in $probe."
        }
    }
} finally {
    try { Stop-Fixture $recorderApp } finally { Stop-Fixture $defaultApp }
}
