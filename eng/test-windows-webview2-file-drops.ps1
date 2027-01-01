#Requires -Version 7.3
param(
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')] [string] $RuntimeIdentifier,
    [string] $NativeDll,
    [string] $ArtifactsPath = $env:CODEX_BUILD_OUT,
    [switch] $InProcessDevTools,
    [switch] $Masked
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
if (!$IsWindows) { throw 'Run this probe on Windows with WebView2.' }
if ($NativeDll -and $InProcessDevTools) { throw 'The in-process fixture builds its own debug adapter.' }
$root = Split-Path $PSScriptRoot -Parent
$rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else { [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier }
$id = [Guid]::NewGuid().ToString('N')
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root 'artifacts' }
$probe = Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "webview2-file-drops-$id"
$profile = Join-Path $probe 'profile'
New-Item -ItemType Directory -Path "$probe/frontend", $profile | Out-Null
if ($Masked) {
    # A 2x1 RGBA mask leaves the left half, including all CDP coordinates, opaque.
    [IO.File]::WriteAllBytes((Join-Path $probe 'fixture-mask.png'), [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAADElEQVR4nGP4DwEMACLmBvoI+gInAAAAAElFTkSuQmCC'))
}
$project = Join-Path $probe 'FileDropProbe.csproj'
$projectXml = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup>
  <ItemGroup><ProjectReference Include="../../src/Sharpite/Sharpite.csproj" /></ItemGroup>
  <Import Project="../../src/Sharpite.Build/Sharpite.targets" />
</Project>
'@
Set-Content -LiteralPath $project $projectXml.Replace('../..', [Security.SecurityElement]::Escape($root))
Set-Content -LiteralPath "$probe/Program.cs" @'
using System.Runtime.InteropServices;
using System.Text.Json;
using Sharpite;
using Sharpite.Fixtures.FileDrop;

if (RuntimeInformation.RuntimeIdentifier != args[0])
    throw new InvalidOperationException("The fixture architecture does not match.");
string root = args[1];
string title = "WebView2 file-drop probe " + args[2];
bool masked = args.Skip(3).Contains("masked", StringComparer.Ordinal);
bool inProcess = args.Skip(3).Contains("in-process", StringComparer.Ordinal);
FileDropBindings.ReadyFile = Path.Combine(root, "page-ready");
using var app = SharpiteApp.CreateBuilder()
    .Identity("org.sharpite.probe.browserdrop." + args[2], "WebView2 file-drop probe")
    .MainWindow(w =>
    {
        w.Title(title).Navigate("/?drop-probe=" + args[2]).UseWebView2FileDrops();
        if (masked) w.Size(400, 300).Borderless().UseWindowsMask(Path.Combine(root, "fixture-mask.png"));
    })
    .Build();
using var lifetime = new CancellationTokenSource();
using var devTools = inProcess ? new FileDropDevTools(app, args[2], lifetime.Token) : null;
app.Error += error => File.AppendAllText(Path.Combine(root, "errors.txt"), error.Message + "\n");
app.WindowReady += window =>
{
    window.FileDropped += path => File.AppendAllText(Path.Combine(root, "paths.jsonl"), JsonSerializer.Serialize(path) + "\n");
    devTools?.Start(title);
    File.WriteAllText(Path.Combine(root, "managed-ready"), "");
};
var finish = Task.Run(async () =>
{
    try
    {
        while (!File.Exists(Path.Combine(root, "finished")))
            await Task.Delay(100, lifetime.Token);
        app.Quit();
    }
    catch (OperationCanceledException) { }
});
try { app.Run(); }
finally
{
    lifetime.Cancel();
    finish.GetAwaiter().GetResult();
}

/// <summary>Confirms the fixture page has an active native bridge document.</summary>
public static class FileDropBindings
{
    internal static string ReadyFile { get; set; } = "";

    /// <summary>Acknowledges the page before it submits the first drop.</summary>
    [JsFunction]
    public static bool FixtureReady()
    {
        File.WriteAllText(ReadyFile, "");
        return true;
    }
}
'@
Copy-Item -LiteralPath "$PSScriptRoot/windows-webview2-file-drop-devtools.cs" -Destination "$probe/FileDropDevTools.cs"
Set-Content -LiteralPath "$probe/frontend/index.html" @'
<!doctype html>
<meta charset="utf-8">
<title>Sharpite WebView2 file-drop probe</title>
<div id="target" style="position:fixed;inset:0">Fixture target</div>
<div id="source" draggable="true" style="position:fixed;left:8px;top:104px;width:144px;height:40px">Drag fixture text</div>
<input id="picked" type="file" hidden>
<script>
globalThis.fixtureDrops = [];
globalThis.fixtureTextDrag = { starts: [], drops: [] };
document.querySelector('#source').addEventListener('dragstart', event => {
    fixtureTextDrag.starts.push(event.isTrusted);
    event.dataTransfer.effectAllowed = 'copy';
    event.dataTransfer.setData('text/plain', 'Sharpite internal drag fixture');
});
const target = document.querySelector('#target');
target.addEventListener('dragover', event => {
    if (event.dataTransfer.types.includes('text/plain')) event.preventDefault();
});
target.addEventListener('drop', event => {
    if (event.dataTransfer.types.includes('text/plain')) {
        fixtureTextDrag.drops.push({
            trusted: event.isTrusted,
            prevented: event.defaultPrevented,
            text: event.dataTransfer.getData('text/plain'),
        });
        event.preventDefault();
        return;
    }
    fixtureDrops.push({
        trusted: event.isTrusted,
        prevented: event.defaultPrevented,
        files: Array.from(event.dataTransfer.files, file => file.name),
    });
});
</script>
<script type="module">
import { fixtureReady } from '/sharpite/bindings.js';
globalThis.fixtureBridgeReady = await fixtureReady();
</script>
'@
Set-Content -LiteralPath "$probe/probe.mjs" @'
import assert from 'node:assert/strict';
import { readFile, readdir, writeFile } from 'node:fs/promises';
import { createConnection } from 'node:net';
import path from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';

const [root, id, transport, mode, ...files] = process.argv.slice(2);
assert(mode === 'regular' || mode === 'masked');
const deadline = AbortSignal.timeout(25000);
async function waitFor(stage, get) {
    try {
        while (!deadline.aborted) {
            const result = await get();
            if (result !== undefined) return result;
            await delay(80, undefined, { signal: deadline });
        }
        deadline.throwIfAborted();
    } catch (error) {
        throw new Error('WebView2 file-drop fixture did not reach ' + stage, { cause: error });
    }
}
async function findDebugger(port) {
    assert.match(port, /^[1-9][0-9]{0,4}$/);
    assert(Number(port) <= 65535);
    const target = await waitFor('its matching CDP page target', async () => {
        const response = await fetch('http://127.0.0.1:' + port + '/json/list', {
            redirect: 'error', signal: deadline,
        }).catch(error => {
            if (error.cause?.code === 'ECONNREFUSED') return;
            throw error;
        });
        if (!response) return;
        assert(response.ok);
        const targets = await response.json();
        return targets.find(page => page.type === 'page' &&
            new URL(page.url).origin === 'https://sharpite.localhost' &&
            new URL(page.url).searchParams.get('drop-probe') === id);
    });
    const endpoint = new URL(target.webSocketDebuggerUrl);
    assert.equal(endpoint.protocol, 'ws:');
    assert.equal(endpoint.hostname, '127.0.0.1');
    assert.equal(endpoint.port, port);
    assert.match(endpoint.pathname, /^\/devtools\/page\/[A-F0-9]+$/i);
    assert.equal(endpoint.search + endpoint.hash + endpoint.username + endpoint.password, '');
    return endpoint;
}

const pending = new Map();
let sequence = 0;
let interceptedDrag;
function receive(message) {
    const response = JSON.parse(message);
    if (response.method === 'Input.dragIntercepted') interceptedDrag = response.params.data;
    const callback = pending.get(response.id);
    if (callback) {
        pending.delete(response.id);
        callback(response);
    }
}

const connection = transport === 'in-process'
    ? connectPipe()
    : connectWebSocket(await findDebugger(transport));
function connectPipe() {
    assert.match(id, /^[a-f0-9]{32}$/);
    const pipe = createConnection('\\\\.\\pipe\\sharpite-file-drop-' + id);
    createInterface({ input: pipe }).on('line', receive);
    return {
        ready: new Promise(resolve => pipe.once('connect', resolve)),
        failed: new Promise((_, reject) => {
            pipe.once('error', reject);
            pipe.once('close', () => reject(new Error('Fixture DevTools pipe closed.')));
        }),
        send: data => pipe.write(data + '\n'),
        close: () => pipe.destroy(),
    };
}
function connectWebSocket(endpoint) {
    const socket = new WebSocket(endpoint);
    socket.addEventListener('message', event => receive(event.data));
    return {
        ready: new Promise(resolve => socket.addEventListener('open', resolve, { once: true })),
        failed: new Promise((_, reject) => {
            socket.addEventListener('error', () => reject(new Error('Fixture CDP connection failed.')), { once: true });
            socket.addEventListener('close', () => reject(new Error('Fixture CDP connection closed.')), { once: true });
        }),
        send: data => socket.send(data),
        close: () => socket.close(),
    };
}
const failed = Promise.race([connection.failed, new Promise((_, reject) => {
    deadline.addEventListener('abort', () => reject(deadline.reason), { once: true });
})]);
const cdp = async (method, params) => {
    const id = ++sequence;
    const result = await Promise.race([failed, new Promise(resolve => {
        pending.set(id, resolve);
        connection.send(JSON.stringify({ id, method, params }));
    })]);
    assert(!result.error, method + ': ' + JSON.stringify(result.error));
    return result.result;
};
const evaluate = async expression => {
    const response = await cdp('Runtime.evaluate', { expression, returnByValue: true });
    assert(!response.exceptionDetails, JSON.stringify(response.exceptionDetails));
    return response.result.value;
};
const paths = () => readFile(path.join(root, 'paths.jsonl'), 'utf8').then(text =>
    text.trim().split(/\r?\n/).map(line => JSON.parse(line)), error => {
    if (error.code === 'ENOENT') return [];
    throw error;
});

try {
    await Promise.race([failed, connection.ready]);
    await waitFor('the active bridge document and managed drop handler', async () =>
        await evaluate('globalThis.fixtureBridgeReady === true && Array.isArray(globalThis.fixtureDrops)') &&
        (await readdir(root)).includes('managed-ready') ? true : undefined);
    if (mode === 'masked') assert.equal(await evaluate('innerWidth / 2 > 25 && innerHeight > 120'), true);
    const dom = await cdp('DOM.getDocument');
    const { nodeId } = await cdp('DOM.querySelector', { nodeId: dom.root.nodeId, selector: '#picked' });
    await cdp('DOM.setFileInputFiles', { nodeId, files: [files[0]] });
    await evaluate(`(() => {
        const fixture = document.querySelector('#picked').files[0];
        for (const file of [new File(['fixture'], 'synthetic.txt'), fixture]) {
            const data = new DataTransfer();
            data.items.add(file);
            document.querySelector('#target').dispatchEvent(new DragEvent('drop', {
                dataTransfer: data, bubbles: true, cancelable: true,
            }));
        }
    })()`);
    const data = { items: [], files, dragOperationsMask: 1 };
    for (const type of ['dragEnter', 'dragOver', 'drop']) {
        await cdp('Input.dispatchDragEvent', { type, x: 25, y: 25, data });
    }
    const drops = await evaluate('fixtureDrops');
    assert.deepEqual(drops, [
        { trusted: false, prevented: false, files: ['synthetic.txt'] },
        { trusted: false, prevented: false, files: [path.basename(files[0])] },
        { trusted: true, prevented: true, files: files.map(file => path.basename(file)) },
    ]);
    const observed = await waitFor('delivery of the exact native file paths', async () => {
        const value = await paths();
        return value.length >= files.length ? value : undefined;
    });
    assert.deepEqual(observed, files);
    console.log('PASS: WebView2 accepted a trusted disk-backed drop with exact managed paths and ignored synthetic drops with in-memory and disk-backed files.');

    // Intercept the in-page source's actual browser drag data without moving the system pointer.
    await cdp('Input.setInterceptDrags', { enabled: true });
    try {
        await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 25, y: 120 });
        await cdp('Input.dispatchMouseEvent', {
            type: 'mousePressed', x: 25, y: 120, button: 'left', buttons: 1, clickCount: 1,
        });
        await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 25, y: 25, button: 'left', buttons: 1 });
        const drag = await waitFor('interception of the internal browser drag', async () => interceptedDrag);
        assert.deepEqual(drag.items.map(({ mimeType, data }) => ({ mimeType, data })), [
            { mimeType: 'text/plain', data: 'Sharpite internal drag fixture' },
        ]);
        for (const type of ['dragEnter', 'dragOver', 'drop']) {
            await cdp('Input.dispatchDragEvent', { type, x: 25, y: 25, data: drag });
        }
        await cdp('Input.dispatchMouseEvent', {
            type: 'mouseReleased', x: 25, y: 25, button: 'left', buttons: 0, clickCount: 1,
        });
    } finally {
        if (!deadline.aborted) await cdp('Input.setInterceptDrags', { enabled: false });
    }
    assert.deepEqual(await evaluate('fixtureTextDrag'), {
        starts: [true],
        drops: [{ trusted: true, prevented: false, text: 'Sharpite internal drag fixture' }],
    });
    assert.deepEqual(await paths(), files);
    console.log('PASS: a trusted internal HTML5 drag delivered text to the page and emitted no additional managed file paths.');
    if (mode === 'masked') console.log('PASS: the same browser file-drop policies held in the opaque half of a PNG-masked WebView2 window.');
} finally {
    connection.close();
    await writeFile(path.join(root, 'finished'), '');
}
'@
$fixtureFiles = @("$probe/fixture one.txt", "$probe/日本語.txt")
foreach ($file in $fixtureFiles) { Set-Content -LiteralPath $file 'Fixture-only contents.' }
$output = Join-Path $probe 'published'
dotnet publish $project -c Release -r $rid --self-contained true -o $output --artifacts-path "$probe/build" -m:1 -p:UseSharedCompilation=false -v:q
if ($NativeDll) { Copy-Item -LiteralPath $NativeDll -Destination (Join-Path $output 'sharpite_native.dll') -Force }
if ($InProcessDevTools) {
    # Keep MSVC's linker paths short even in the fixture's isolated build workspace.
    $native = Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "cdp-$id"
    $target = switch ($rid) {
        'win-x64' { 'x86_64-pc-windows-msvc' }
        'win-x86' { 'i686-pc-windows-msvc' }
        'win-arm64' { 'aarch64-pc-windows-msvc' }
    }
    cargo build --locked --manifest-path "$root/rust/Cargo.toml" --target $target --target-dir $native `
        -p sharpite_native --features windows-devtools-fixture
    Copy-Item -LiteralPath "$native/$target/debug/sharpite_native.dll" -Destination $output -Force
    cargo clean --manifest-path "$root/rust/Cargo.toml" --target-dir $native
    $transport = 'in-process'
    Write-Host 'Using the debug fixture adapter and a current-user pipe to invoke DevTools without a browser listener.'
} else {
    # Verify the owner of the ephemeral loopback listener before connecting.
    $reservation = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $reservation.Start()
    try { $port = $reservation.LocalEndpoint.Port }
    finally { $reservation.Stop() }
    $transport = [string] $port
}
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $output 'FileDropProbe.exe'))
$start.UseShellExecute = $false
$start.WorkingDirectory = $probe
foreach ($name in @($start.Environment.Keys | Where-Object { $_ -like 'WEBVIEW2_*' })) {
    [void] $start.Environment.Remove($name)
}
$start.Environment['WEBVIEW2_USER_DATA_FOLDER'] = $profile
$browserArgs = '--disable-background-networking --disable-component-update'
if (!$InProcessDevTools) { $browserArgs += " --remote-debugging-address=127.0.0.1 --remote-debugging-port=$port" }
$start.Environment['WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS'] = $browserArgs
foreach ($arg in @($rid, $probe, $id)) { $start.ArgumentList.Add($arg) }
if ($InProcessDevTools) { $start.ArgumentList.Add($transport) }
$mode = if ($Masked) { 'masked' } else { 'regular' }
if ($Masked) { $start.ArgumentList.Add($mode) }

function Write-CdpStartupDiagnostics([int] $hostProcess, [int] $expectedPort) {
    try {
        $owned = @(Get-CimInstance Win32_Process -Filter "Name = 'msedgewebview2.exe'" |
            Where-Object { $_.ParentProcessId -eq $hostProcess -or
                ($_.CommandLine -and $_.CommandLine.Contains($profile, [StringComparison]::OrdinalIgnoreCase)) })
        $main = @($owned | Where-Object { $_.CommandLine -and $_.CommandLine -notmatch '(?:^|\s)--type=' })
        # Report observed flags rather than browser command lines or policy values of arbitrary types.
        $profileMatched = @($main | Where-Object {
            $_.CommandLine.Contains($profile, [StringComparison]::OrdinalIgnoreCase)
        }).Count
        $portMatched = @($main | Where-Object {
            $_.CommandLine -match ('(?:^|\s|")--remote-debugging-port={0}(?:\s|"|$)' -f $expectedPort)
        }).Count
        $versions = @($main | ForEach-Object {
            if ($_.ExecutablePath -and (Test-Path -LiteralPath $_.ExecutablePath -PathType Leaf)) {
                (Get-Item -LiteralPath $_.ExecutablePath).VersionInfo.FileVersion -replace '[^0-9.]'
            }
        } | Where-Object { $_ } | Select-Object -Unique)
        $listenerKinds = @(Get-NetTCPConnection -LocalPort $expectedPort -State Listen -ErrorAction SilentlyContinue |
            ForEach-Object {
                if ($_.LocalAddress -eq '127.0.0.1') { 'IPv4 loopback' }
                elseif ($_.LocalAddress -eq '::1') { 'IPv6 loopback' }
                else { 'another address' }
            } | Select-Object -Unique)
        Write-Warning ("CDP startup: host-ready={0}, page-bridge-ready={1}, WebView2 processes={2}, browser roots={3}, profile matches={4}, port flag matches={5}, runtimes=[{6}], listeners=[{7}]." -f
            (Test-Path -LiteralPath "$probe/managed-ready"), (Test-Path -LiteralPath "$probe/page-ready"),
            $owned.Count, $main.Count, $profileMatched, $portMatched, ($versions -join ', '), ($listenerKinds -join ', '))
    }
    catch { Write-Warning 'The fixture could not read WebView2 process and listener diagnostics.' }
}

$process = [Diagnostics.Process]::Start($start)
try {
    $startupDeadline = [DateTime]::UtcNow.AddSeconds(25)
    while ($true) {
        if ($process.HasExited) { throw "The WebView2 fixture exited before starting CDP, code $($process.ExitCode)." }
        if ($InProcessDevTools) {
            if (Test-Path -LiteralPath "$probe/managed-ready") { break }
            if ([DateTime]::UtcNow -ge $startupDeadline) { throw 'The in-process WebView2 DevTools fixture did not become ready.' }
        } else {
            $listener = Get-NetTCPConnection -LocalAddress '127.0.0.1' -LocalPort $port -State Listen -ErrorAction SilentlyContinue
            if ($listener) {
                $browser = Get-CimInstance Win32_Process -Filter "ProcessId=$($listener.OwningProcess)"
                if ($browser.Name -ne 'msedgewebview2.exe' -or
                    !$browser.CommandLine -or !$browser.CommandLine.Contains($profile, [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'The loopback CDP listener does not belong to the fixture WebView2 profile.'
                }
                break
            }
            if ([DateTime]::UtcNow -ge $startupDeadline) {
                Write-CdpStartupDiagnostics $process.Id $port
                throw 'The fixture WebView2 profile did not open its loopback CDP listener.'
            }
        }
        Start-Sleep -Milliseconds 150
    }
    node "$probe/probe.mjs" $probe $id $transport $mode @fixtureFiles
    if (!$process.WaitForExit(7000)) { throw 'The fixture process did not close after CDP detached.' }
    if ($process.ExitCode -ne 0) { throw "The WebView2 fixture exited with $($process.ExitCode)." }
} finally {
    if (!$process.HasExited) { $process.Kill($true); [void] $process.WaitForExit(5000) }
    $process.Dispose()
    if (Test-Path -LiteralPath "$probe/errors.txt") { Get-Content -LiteralPath "$probe/errors.txt" }
}
$shutdownDeadline = [DateTime]::UtcNow.AddSeconds(12)
do {
    $writers = Get-CimInstance Win32_Process -Filter "Name = 'msedgewebview2.exe'" |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($profile, [StringComparison]::OrdinalIgnoreCase) }
    if (!$writers) { break }
    Start-Sleep -Milliseconds 200
} while ([DateTime]::UtcNow -lt $shutdownDeadline)
if ($writers) { throw 'The file-drop fixture still owns WebView2 profile processes.' }
Start-Sleep -Milliseconds 300
