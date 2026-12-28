#Requires -Version 7.3
param([switch] $Chromium, [switch] $BuildOnly, [string] $RuntimeIdentifier)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/navigation-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/NavigationProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

if (args.Contains("--expect-x86") && RuntimeInformation.ProcessArchitecture != Architecture.X86)
    throw new PlatformNotSupportedException("The navigation probe requires an x86 process.");
var chromium = args.Contains("--chromium");
var disableAutofill = OperatingSystem.IsWindows() && !chromium;
using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.navigation." + Guid.NewGuid().ToString("N"), "Navigation probe")
    .UseBackend(chromium ? WebViewBackend.Chromium : WebViewBackend.System)
    .MainWindow(w => w.AllowDesktop(DesktopAccess.WebView | DesktopAccess.Window)
        .UseBindingPolicy(Probe.Authorize)
        .DisableWebView2GeneralAutofill(disableAutofill)
        .UseWebView2OverlayScrollbars(disableAutofill))
    .Window("denied", w =>
    {
        w.Navigate("/denied.html");
        if (!chromium)
            w.SetWebViewPermission(WebViewPermission.Camera, WebViewPermissionDecision.Deny)
                .SetWebViewPermission(WebViewPermission.Microphone, WebViewPermissionDecision.Deny);
    })
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 60, error => {
    if (error is null) {
        Console.WriteLine("PASS: webview zoom, history round trips, reload lifetime and peer permission");
        Console.WriteLine("PASS: outbound events use the committed origin and respect a revoked grant");
        if (disableAutofill) Console.WriteLine("PASS: WebView2 general autofill disabled before navigation");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine($"Navigation probe failed ({Probe.StageName}): {error}");
    app.Quit();
});
Probe.App = app;
Probe.Smoke = smoke;
Probe.ExpectOverlay = disableAutofill;
Probe.ExpectedOrigin = OperatingSystem.IsWindows() || chromium ? "https://sharpite.localhost" : "sharpite://localhost";
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += w => { if (w.Name == "main") smoke.Begin("navigation and webview controls"); };
app.Run();

/// <summary>Desktop navigation qualification helpers.</summary>
public static class Probe {
    internal static SharpiteApp App = null!;
    internal static SmokeTest Smoke = null!;
    internal static bool ExpectOverlay;
    internal static string ExpectedOrigin = "";
    internal static string StageName = "startup";
    private static volatile bool noticesRevoked;
    private static readonly TaskCompletionSource Armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TaskCompletionSource Peer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static bool Authorize(BindingPolicyContext context)
    {
        if (context.Command is not ("identityNotice" or "identityFence")) return true;
        if (context.WindowName != "main" || context.SourceOrigin != ExpectedOrigin) return false;
        return context is not { Command: "identityNotice", Operation: "event" } || !noticesRevoked;
    }

    /// <summary>Send one authorized event, revoke it, then send another event the page still permits.</summary>
    [JsFunction] public static async Task PublishIdentityEvents()
    {
        await App.BroadcastAsync(new IdentityNotice("allowed"));
        noticesRevoked = true;
        await App.BroadcastAsync(new IdentityNotice("revoked"));
        await App.BroadcastAsync(new IdentityFence("complete"));
    }
    /// <summary>Report the current probe stage.</summary>
    [JsFunction] public static void Stage(string name) { StageName = name; Console.WriteLine("Navigation probe: " + name); }
    /// <summary>Check that an overflowing Windows overlay scrollbar leaves the full client width.</summary>
    [JsFunction] public static bool CheckScrollbar(int width, int clientWidth) {
        if (!ExpectOverlay) return true;
        if (width <= 0 || clientWidth != width) {
            Stage($"overlay scrollbar reserved {width - clientWidth} CSS pixels");
            return false;
        }
        Console.WriteLine("PASS: WebView2 overlay scrollbar leaves the full client width");
        return true;
    }
    /// <summary>Check the native state once the engine applies an asynchronous change.</summary>
    [JsFunction] public static async Task<bool> State(int zoom, bool back, bool forward) {
        WindowState? last = null;
        for (var i = 0; i < 100; i++) {
            last = await App.MainWindow.GetStateAsync();
            if (last.Zoom == zoom && last.CanGoBack == back && last.CanGoForward == forward) return true;
            await Task.Delay(50);
        }
        Stage($"state mismatch expected {zoom}/{back}/{forward}, got {last?.Zoom}/{last?.CanGoBack}/{last?.CanGoForward}");
        return false;
    }
    /// <summary>Navigate from the host so the browser records a non-redirect history entry.</summary>
    [JsFunction] public static void OpenSecond() => App.MainWindow.Navigate("/second.html");
    /// <summary>Navigate using the native host API.</summary>
    [JsFunction] public static void HostForward() => App.MainWindow.GoForward();
    /// <summary>Hold a request until its document is replaced.</summary>
    [JsFunction] public static async Task Hold(CancellationToken cancellationToken) {
        Armed.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, cancellationToken); }
        finally { Canceled.TrySetResult(); }
    }
    /// <summary>Wait until the held request has started.</summary>
    [JsFunction] public static Task WaitArmed() => Armed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    /// <summary>Verify reload canceled the old document's request.</summary>
    [JsFunction] public static Task WaitCanceled() => Canceled.Task.WaitAsync(TimeSpan.FromSeconds(10));
    /// <summary>Report permission checks from the ungranted peer.</summary>
    [JsFunction] public static async Task PeerResult(bool passed) {
        var state = await App.GetWindow("denied").GetStateAsync();
        if (!passed || state.Zoom != 100) { Smoke.Fail($"ungranted peer passed={passed}, zoom={state.Zoom}"); return; }
        Peer.TrySetResult();
    }
    /// <summary>Complete after the peer also passed.</summary>
    [JsFunction] public static async Task Finish(bool passed) {
        if (!passed) { Smoke.Fail("frontend reported a failed check"); return; }
        try { await Peer.Task.WaitAsync(TimeSpan.FromSeconds(10)); Smoke.Pass(); }
        catch (TimeoutException) { Smoke.Fail("ungranted peer did not complete"); }
    }
}

/// <summary>Probe event with a revocable outbound grant.</summary>
/// <param name="Value">The fixture value.</param>
public sealed record IdentityNotice(string Value) : IEvent;

/// <summary>Probe event sent after the preceding notifications.</summary>
/// <param name="Value">The fixture value.</param>
public sealed record IdentityFence(string Value) : IEvent;
'@
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Navigation first</title><body data-page="first"><script type="module" src="./probe.js"></script>'
Set-Content "$probe/frontend/second.html" '<!doctype html><meta charset="utf-8"><title>Navigation second</title><body data-page="second"><script type="module" src="./probe.js"></script>'
Set-Content "$probe/frontend/denied.html" '<!doctype html><meta charset="utf-8"><title>Navigation denied</title><body><script type="module" src="./denied.js"></script>'
Set-Content "$probe/frontend/frame.html" @'
<!doctype html><meta charset="utf-8"><title>Embedded fixture</title>
<script>
parent.postMessage({kind: 'fixture-frame', bridge: Object.prototype.hasOwnProperty.call(window, '__sharpite')}, '*');
</script>
'@
Set-Content "$probe/frontend/denied.js" @'
import {desktop, peerResult} from './sharpite/bindings.js';
const denied = promise => promise.then(() => false, error => error.message === 'forbidden');
try {
  const checks = await Promise.all([
    denied(desktop.webView.setZoom(200)), denied(desktop.webView.goBack()),
    denied(desktop.webView.goForward()), denied(desktop.webView.reload()),
    denied(desktop.window.getState())
  ]);
  await peerResult(checks.every(Boolean));
} catch { await peerResult(false); }
'@
Set-Content "$probe/frontend/probe.js" @'
import {desktop, events, publishIdentityEvents, stage, state, checkScrollbar, openSecond, hostForward, hold, waitArmed, waitCanceled, finish} from './sharpite/bindings.js';
const page = document.body.dataset.page;
const phaseKey = 'sharpite-navigation-probe-phase';
let running = false;
async function verifyFrameBoundary() {
  const frame = document.createElement('iframe');
  frame.hidden = true;
  frame.src = './frame.html';
  let onMessage;
  let onViolation;
  let timeout;
  try {
    const result = await new Promise((resolve, reject) => {
      onMessage = event => {
        if (event.source !== frame.contentWindow || event.data?.kind !== 'fixture-frame') return;
        if (event.data.bridge === false) resolve('the embedded document had no bridge');
        else reject(new Error('the embedded document received the local binding bridge'));
      };
      onViolation = event => {
        if (event.disposition === 'enforce' && ['frame-src', 'child-src'].includes(event.effectiveDirective))
          resolve('the default CSP blocked the embedded document');
      };
      addEventListener('message', onMessage);
      document.addEventListener('securitypolicyviolation', onViolation);
      timeout = setTimeout(() => reject(new Error('the embedded document did not report a bridge or CSP result')), 8000);
      document.body.append(frame);
    });
    await stage(result);
  } finally {
    clearTimeout(timeout);
    removeEventListener('message', onMessage);
    document.removeEventListener('securitypolicyviolation', onViolation);
    frame.remove();
  }
}
async function verifyOutboundPolicy() {
  const notices = [];
  const offNotice = events.identityNotice.on(({value}) => notices.push(value));
  let offFence;
  let timeout;
  try {
    const fence = new Promise((resolve, reject) => {
      offFence = events.identityFence.on(({value}) => resolve(value));
      timeout = setTimeout(() => reject(new Error('outbound event policy did not deliver the authorized event')), 8000);
    });
    const [, value] = await Promise.all([publishIdentityEvents(), fence]);
    if (value !== 'complete' || notices.length !== 1 || notices[0] !== 'allowed')
      throw new Error('outbound event grants did not preserve the allowed event and suppress the revoked event');
  } finally {
    clearTimeout(timeout);
    offFence();
    offNotice();
  }
}
async function verify(zoom, back, forward) {
  if (!await state(zoom, back, forward)) throw Error('native state mismatch');
  const current = await desktop.window.getState();
  if (current.zoom !== zoom || current.canGoBack !== back || current.canGoForward !== forward)
    throw Error('binding state mismatch ' + JSON.stringify(current));
}
async function run() {
  if (running) return;
  running = true;
  try {
    const phase = Number(sessionStorage.getItem(phaseKey) || '0');
    await stage(page + ' phase ' + phase);
    if (page === 'first' && phase === 0) {
      const scroller = document.createElement('div');
      scroller.style.cssText = 'width:100px;height:40px;overflow-y:scroll';
      const content = document.createElement('div');
      content.style.height = '200px';
      scroller.append(content);
      document.body.append(scroller);
      const scrollbarOk = scroller.scrollHeight > scroller.clientHeight &&
        await checkScrollbar(scroller.offsetWidth, scroller.clientWidth);
      scroller.remove();
      if (!scrollbarOk) throw Error('unexpected scrollbar layout');
      await verify(100, false, false);
      await verifyOutboundPolicy();
      await verifyFrameBoundary();
      await desktop.webView.setZoom(25); await verify(25, false, false);
      await desktop.webView.zoomIn(); await verify(35, false, false);
      await desktop.webView.setZoom(500); await verify(500, false, false);
      await desktop.webView.zoomOut(); await verify(490, false, false);
      await desktop.webView.resetZoom(); await verify(100, false, false);
      for (const bad of [24, 501]) {
        let rejected = false;
        try { await desktop.webView.setZoom(bad); } catch { rejected = true; }
        if (!rejected) throw Error('accepted out-of-range zoom ' + bad);
      }
      if (document.readyState !== 'complete') await new Promise(resolve => addEventListener('load', resolve, {once: true}));
      sessionStorage.setItem(phaseKey, '1');
      void openSecond().catch(() => {});
    } else if (page === 'second' && phase === 1) {
      await stage('second document history length ' + history.length);
      await verify(100, true, false);
      sessionStorage.setItem(phaseKey, '2');
      void desktop.webView.goBack().catch(() => {});
    } else if (page === 'first' && phase === 2) {
      await verify(100, false, true);
      sessionStorage.setItem(phaseKey, '3');
      void hostForward().catch(() => {});
    } else if (page === 'second' && phase === 3) {
      await verify(100, true, false);
      void hold().catch(() => {});
      await waitArmed();
      sessionStorage.setItem(phaseKey, '4');
      void desktop.webView.reload().catch(() => {});
    } else if (page === 'second' && phase === 4) {
      await waitCanceled();
      await verify(100, true, false);
      await finish(true);
    } else throw Error('unexpected page/phase ' + page + '/' + phase);
  } catch (error) {
    await stage('failure: ' + (error?.message || error));
    await finish(false);
  } finally { running = false; }
}
addEventListener('pageshow', event => { if (event.persisted) void run(); });
void run();
'@
$options = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($RuntimeIdentifier) {
    $output = "$probe/published"
    dotnet publish "$probe/NavigationProbe.csproj" -c Release -r $RuntimeIdentifier --self-contained true -o $output -m:1 -p:UseSharedCompilation=false -v:q @options
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build "$probe/NavigationProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @options
}
$exe = "$output/NavigationProbe$(if ($IsWindows) { '.exe' })"
if ($BuildOnly) { $exe; return }
$arguments = @(
    if ($Chromium) { '--chromium' }
    if ($RuntimeIdentifier -eq 'win-x86') { '--expect-x86' }
)
Invoke-SharpiteSmoke $exe $arguments -TimeoutSeconds 90
