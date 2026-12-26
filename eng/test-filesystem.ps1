#Requires -Version 7.3
param([switch] $Chromium, [switch] $CheckIdle, [switch] $NativeAot)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/filesystem-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/FilesystemProbe.csproj"
Set-Content "$probe/Program.cs" @'
using Sharpite;
using Sharpite.Samples;

var fixture = Environment.GetEnvironmentVariable("SHARPITE_FS_PROBE_ROOT") ?? Path.Combine(AppContext.BaseDirectory, "filesystem fixture");
var work = Directory.CreateDirectory(Path.Combine(fixture, "work")).FullName;
var reference = Directory.CreateDirectory(Path.Combine(fixture, "reference")).FullName;
var hidden = Directory.CreateDirectory(Path.Combine(fixture, "hidden")).FullName;
File.WriteAllText(Path.Combine(reference, "readme.txt"), "Read only Å");
var outside = Path.Combine(hidden, "outside.txt");
File.WriteAllText(outside, "outside the grant");
var large = new byte[710005];
for (int i = 0; i < large.Length; i++) large[i] = (byte)(i % 251);
File.WriteAllBytes(Path.Combine(work, "large.bin"), large);
using (var movie = File.Create(Path.Combine(work, "stream.bin")))
{
    movie.WriteByte(11);
    movie.Position = 32 * 1024 * 1024;
    movie.WriteByte(22);
    movie.Position = 64 * 1024 * 1024 + 8;
    movie.WriteByte(33);
}
Probe.CheckLinks = !OperatingSystem.IsWindows();
Probe.CheckFifo = args.Contains("--fifo");
Probe.CheckIdle = args.Contains("--check-idle");
Probe.LifecyclePath = Path.Combine(work, "document-owned.bin");
File.WriteAllBytes(Probe.LifecyclePath, [1]);
Probe.CheckHardLink = File.Exists(Path.Combine(work, "shared.bin"));
var link = Path.Combine(work, "outside-link");
if (Probe.CheckLinks && new FileInfo(link).LinkTarget is null) File.CreateSymbolicLink(link, outside);

var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.filesystem." + Guid.NewGuid().ToString("N"), "Filesystem probe")
    .AddFileRoot("work", work).AddFileRoot("reference", reference).AddFileRoot("hidden", hidden)
    .CaptureFrontendErrors().MainWindow(w => w.Profile("filesystem")
        .AllowFileAssets()
        .AllowFileRoot("work", FileRootAccess.ReadWrite | FileRootAccess.Delete | FileRootAccess.Watch)
        .AllowFileRoot("reference", FileRootAccess.Read));
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, Probe.CheckIdle ? 65 : 30, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: scoped filesystem operations, file handles and watch lifecycle");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("the scoped filesystem checks");
app.Run();

/// <summary>Exposes fixture options and records the browser smoke outcome.</summary>
public static class Probe
{
    internal static SmokeTest Smoke = null!;
    internal static bool CheckLinks, CheckFifo, CheckIdle, CheckHardLink;
    internal static string LifecyclePath = null!;
    /// <summary>Returns the checks supported by this fixture.</summary>
    [JsFunction] public static bool[] Mode() => [CheckLinks, CheckFifo, CheckIdle, CheckHardLink, OperatingSystem.IsWindows() || OperatingSystem.IsLinux()];
    /// <summary>Checks whether the test file still has a host-owned descriptor.</summary>
    [JsFunction] public static bool HandleHeld()
    {
        if (OperatingSystem.IsLinux())
            return Directory.EnumerateFiles("/proc/self/fd").Any(fd => new FileInfo(fd).LinkTarget == LifecyclePath);
        if (!OperatingSystem.IsWindows()) return false;
        try { using var file = File.Open(LifecyclePath, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
        catch (IOException) { return true; }
    }
    /// <summary>Records a completed check.</summary>
    [JsFunction] public static void Checkpoint(string message) => Console.WriteLine(message);
    /// <summary>Completes the webview interaction.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><head><meta charset="utf-8"></head><body>Sharpite filesystem probe<script type="module">
import {desktop, mode, checkpoint, finish, handleHeld} from './sharpite/bindings.js';
const {fs} = desktop;
const work = 'work';
function verify(ok, reason) { if (!ok) throw new Error(reason); }
async function rejects(pending, code) {
  try { await pending; }
  catch (error) { verify(error.message === code, `Expected ${code}, got ${error.message}`); return; }
  throw new Error(`Expected ${code}`);
}
async function waitForChange(watch, path, idle, matches = () => true, inScope = () => true) {
  let timer;
  try {
    return await Promise.race([
      (async () => {
        while (true) {
          const item = await watch.next();
          verify(!item.done && inScope(item.value) && !item.value.path.includes('.sharpite-file-'), 'Unexpected watch event');
          if (item.value.path === path && item.value.kind !== 'ready' && matches(item.value)) return item.value;
        }
      })(),
      new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('The filesystem watcher did not report the written path.')), idle ? 40000 : 5000); }),
    ]);
  } finally { clearTimeout(timer); }
}
async function checkWatchTargets(links) {
  const directory = 'watches/included';
  const state = 'watches/state.txt';
  const future = 'watches/future.txt';
  const neighbor = 'watches/neighbor.txt';
  const nested = directory + '/sub/report.txt';
  await fs.mkdir(work, directory + '/sub', true);
  await fs.writeTextFile(work, state, 'original');
  await rejects(fs.watch(work, 'watches/missing/file.txt').next(), 'fs_not_found');
  await rejects(fs.watch(work, []).next(), 'fs_limit');
  await rejects(fs.watch(work, state, { debounceMs: 30001 }).next(), 'fs_limit');
  if (links) await rejects(fs.watch(work, 'outside-link').next(), 'forbidden');

  const single = fs.watch(work, state);
  const grouped = fs.watch(work, [state, future, directory, directory + '/sub'], { recursive: true, debounceMs: 150 });
  const onlyState = event => event.path === state && event.oldPath === null;
  const included = path => path === state || path === future || path === directory || path.startsWith(directory + '/');
  const onlyGroup = event => included(event.path) && (event.oldPath === null || included(event.oldPath));
  try {
    const [openedFile, openedGroup] = await Promise.all([single.next(), grouped.next()]);
    verify(openedFile.value?.kind === 'ready' && openedFile.value.path === state, 'The path watch did not start.');
    verify(openedGroup.value?.kind === 'ready' && openedGroup.value.path === '', 'The group did not issue one ready event.');
    await rejects(fs.watch(work, Array.from({ length: 12 }, (_, i) => `watches/unused-${i}.txt`)).next(), 'fs_limit');
    await fs.writeTextFile(work, neighbor, 'unwatched');
    const beforeReplace = performance.now();
    await fs.writeTextFile(work, state, 'replacement');
    await waitForChange(single, state, false, undefined, onlyState);
    await waitForChange(grouped, state, false, undefined, onlyGroup);
    verify(performance.now() - beforeReplace >= 125, 'The grouped watch ignored its debounce window.');
    await fs.writeTextFile(work, nested, 'recursive');
    await waitForChange(grouped, nested, false, undefined, onlyGroup);
    await fs.rename(work, state, future);
    await waitForChange(single, state, false, event => event.kind === 'deleted', onlyState);
    const arrival = await waitForChange(grouped, future, false, event => event.kind !== 'deleted', onlyGroup);
    if (arrival.kind === 'renamed') verify(arrival.oldPath === state, 'The grouped rename lost its source.');
    await fs.rename(work, future, state);
    await waitForChange(single, state, false, event => event.kind === 'changed' || event.kind === 'created', onlyState);
    verify(await fs.readTextFile(work, state) === 'replacement', 'The watch missed recreation of its target.');
  } finally { await Promise.all([single.return(), grouped.return()]); }
  await checkpoint('OK: single and grouped watches handled atomic replacement, recursive events and renames within their scopes');
}

async function checkScopedFiles() {
  const [links, fifo, idle, hardLink, checkLease] = await mode();
  verify(JSON.stringify(await fs.roots()) === '["reference","work"]', 'A root was missing or exposed without a grant.');
  verify(await fs.readTextFile('reference', 'readme.txt') === 'Read only Å', 'Read permission did not work.');
  await rejects(fs.readFile('hidden', 'outside.txt'), 'forbidden');
  await rejects(fs.readFile(work, '../hidden/outside.txt'), 'forbidden');
  await rejects(fs.readFile(work, '/large.bin'), 'forbidden');
  await rejects(fs.writeTextFile('reference', 'readme.txt', 'denied'), 'forbidden');
  await rejects(fs.watch('reference', '').next(), 'forbidden');
  await rejects(fs.remove(work, '', true), 'forbidden');
  if (links) await rejects(fs.readFile(work, 'outside-link'), 'forbidden');
  if (links) await rejects(fs.stat(work, 'outside-link'), 'forbidden');
  if (fifo) await rejects(fs.readFile(work, 'pipe'), 'fs_io');
  await checkpoint('OK: independent root grants, traversal, links and root removal are scoped');
  if (fifo) await checkpoint('OK: a named pipe was rejected without blocking');

  await fs.mkdir(work, 'scratch/sub', true);
  const idleFile = idle ? await fs.open(work, 'large.bin') : undefined;
  const watcher = fs.watch(work, 'scratch', true);
  try {
    const ready = await watcher.next();
    verify(ready.value?.kind === 'ready', 'Watch never became ready.');
    const path = 'scratch/sub/report #100%.bin';
    const bytes = new Uint8Array(390013);
    for (let i = 0; i < bytes.length; i++) bytes[i] = i % 251;
    const view = bytes.subarray(5, -7);
    const observed = waitForChange(watcher, path, idle);
    const writing = async () => {
      if (idle) await new Promise(resolve => setTimeout(resolve, 31000));
      await fs.writeFile(work, path, view, 'create');
    };
    await Promise.all([observed, writing()]);
    if (idleFile) {
      verify((await idleFile.read(1)).byteLength === 1, 'An idle file handle expired.');
      await checkpoint('OK: a watch and an open file survived the bridge deadline');
    }
    const record = await fs.stat(work, path);
    verify(record?.size === view.length && record.kind === 'file', 'Invalid byte length or metadata.');
    verify(typeof record.accessed === 'string' && typeof record.readOnly === 'boolean', 'Missing file metadata.');
    const directory = await fs.stat(work, 'scratch/sub');
    verify(directory?.kind === 'directory' && typeof directory.accessed === 'string', 'Missing directory metadata.');
    const actual = new Uint8Array(await fs.readFile(work, path));
    verify(actual.length === view.length && actual.every((value, i) => value === view[i]), 'Binary contents changed.');
    await rejects(fs.writeTextFile(work, path, 'must not overwrite', 'create'), 'fs_io');
    await fs.copyFile(work, path, 'scratch/copy.bin');
    await fs.rename(work, 'scratch/copy.bin', 'scratch/renamed.bin');
    verify((await fs.stat(work, 'scratch/renamed.bin'))?.size === view.length && await fs.stat(work, 'scratch/copy.bin') === null, 'Copy or rename did not finish.');
    await fs.writeTextFile(work, 'scratch/note.txt', 'First Å\n');
    await fs.writeTextFile(work, 'scratch/note.txt', 'Second ☀', 'append');
    verify(await fs.readTextFile(work, 'scratch/note.txt') === 'First Å\nSecond ☀', 'Text append did not preserve the data.');
    const listing = await fs.readDir(work, 'scratch');
    verify(listing.map(entry => entry.name).join('|') === 'note.txt|renamed.bin|sub', 'Directory results differed.');
    verify(listing.every(entry => typeof entry.readOnly === 'boolean'), 'Directory entries lack metadata.');
    verify((await fs.stat(work, path))?.size === view.length, 'A refused overwrite changed the original file.');
  } finally {
    await watcher.return?.();
    await idleFile?.close();
  }

  let offset = 0;
  let chunks = 0;
  for await (const data of fs.readChunks(work, 'large.bin')) {
    ++chunks;
    for (const byte of new Uint8Array(data)) verify(byte === offset++ % 251, 'Streamed bytes were out of order.');
  }
  verify(offset === 710005 && chunks > 1, 'The large file stream was incomplete.');
  await rejects(fs.assetUrl('hidden', 'outside.txt'), 'forbidden');
  const assetUrl = await fs.assetUrl(work, 'large.bin');
  const assetHead = await fetch(assetUrl, { method: 'HEAD' });
  verify(assetHead.ok && assetHead.headers.get('content-length') === '710005', 'The named-root asset reported the wrong size.');
  const assetTail = await fetch(assetUrl, { headers: { Range: 'bytes=709999-710004' } });
  const ranged = new Uint8Array(await assetTail.arrayBuffer());
  verify(assetTail.status === 206 && assetTail.headers.get('content-range') === 'bytes 709999-710004/710005' &&
    ranged.length === 6 && ranged.every((value, i) => value === (709999 + i) % 251), 'The named-root asset returned the wrong range.');
  verify(await fs.revokeAssetUrl(assetUrl) && (await fetch(assetUrl)).status === 404, 'The named-root asset remained readable after revocation.');
  await checkpoint('OK: named-root asset scope, HEAD, range and revocation');
  const streamUrl = await fs.assetUrl(work, 'stream.bin');
  const expectedSize = 64 * 1024 * 1024 + 9;
  const firstReader = (await fetch(streamUrl)).body.getReader();
  verify((await firstReader.read()).value?.[0] === 11, 'The canceled stream returned the wrong prefix.');
  await firstReader.cancel();
  const response = await fetch(streamUrl);
  verify(response.ok && response.headers.get('content-length') === String(expectedSize), 'The large asset reported the wrong size.');
  const reader = response.body.getReader();
  const markers = new Map([[0, 11], [32 * 1024 * 1024, 22], [expectedSize - 1, 33]]);
  let received = 0;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    for (const [position, byte] of markers) {
      if (position >= received && position < received + value.length)
        verify(value[position - received] === byte,
          `Wrong byte at asset offset ${position}: expected ${byte}, received ${value[position - received]}.`);
    }
    received += value.length;
  }
  verify(received === expectedSize, `The large asset stopped after ${received} bytes.`);
  verify(await fs.revokeAssetUrl(streamUrl) && (await fetch(streamUrl)).status === 404, 'The large asset URL remained readable after revocation.');
  await checkpoint('OK: whole asset streaming beyond 64 MiB, reader cancellation and retry');
  await rejects(fs.remove(work, 'scratch'), 'fs_io');
  verify(await fs.remove(work, 'scratch', true) && await fs.stat(work, 'scratch') === null, 'Recursive removal did not finish.');
  verify(!await fs.remove(work, 'scratch', true), 'A missing item was reported as removed.');
  await checkpoint('OK: raw binary, UTF-8 append, copy, rename, listing, streaming, removal and watch cancellation');
  await checkWatchTargets(links);

  await rejects(fs.open('reference', 'readme.txt', { access: 'readWrite' }), 'forbidden');
  await rejects(fs.open(work, 'missing-handle.bin'), 'fs_not_found');
  await rejects(fs.open(work, 'large.bin', { truncate: true }), 'forbidden');
  await rejects(fs.open(work, 'large.bin', { access: 'write', create: 'exclusive' }), 'fs_io');
  if (links) await rejects(fs.open(work, 'outside-link', { access: 'write' }), 'forbidden');
  if (fifo) await rejects(fs.open(work, 'pipe', { access: 'write', create: 'ifMissing' }), 'fs_io');
  if (hardLink) {
    await rejects(fs.open(work, 'shared.bin', { access: 'write', truncate: true }), 'fs_io');
    await rejects(fs.open(work, 'shared.bin', { append: true }), 'fs_io');
    await rejects(fs.truncate(work, 'shared.bin'), 'fs_io');
    verify(await fs.readTextFile(work, 'shared.bin') === 'outside the grant', 'A hard link was mutated.');
  }

  const output = 'streamed.bin';
  const writer = await fs.open(work, output, { access: 'write', create: 'exclusive' });
  try {
    await rejects(writer.read(1), 'forbidden');
    await rejects(writer.stat(), 'forbidden');
    await rejects(writer.seek(0, 'end'), 'forbidden');
    for await (const chunk of fs.readChunks(work, 'large.bin')) await writer.write(chunk);
  } finally { await writer.close(); }
  await rejects(writer.write(Uint8Array.of(0)), 'fs_closed');
  verify((await fs.stat(work, output))?.size === 710005, 'Chunked writes did not produce the full file.');

  const editor = await fs.open(work, output, { access: 'readWrite' });
  try {
    const seek = editor.seek(-2, 'end');
    const write = editor.write(Uint8Array.of(0, 80, 81, 0).subarray(1, 3));
    verify(await seek === 710003, 'End-relative seek returned the wrong offset.');
    await write;
    verify(await editor.seek(-2, 'current') === 710003, 'Write did not move the cursor.');
    verify((await editor.stat()).size === 710005, 'The handle stat reported the wrong size.');
    verify(new Uint8Array(await editor.read(4)).join() === '80,81', 'The short read returned the wrong bytes.');
    verify((await editor.read(1)).byteLength === 0, 'End of file should return an empty buffer.');
    await editor.truncate(3);
    verify(await editor.seek(0, 'current') === 710005, 'Handle truncation moved the cursor.');
    await editor.truncate(5);
    await editor.seek(0);
    verify(new Uint8Array(await editor.read(5)).join() === '0,1,2,0,0', 'Truncation and extension returned the wrong bytes.');
    await rejects(editor.seek(-1), 'fs_limit');
  } finally { await editor.close(); }
  await fs.truncate(work, output, 2);
  verify((await fs.stat(work, output))?.size === 2, 'Direct truncation did not resize the file.');
  const replacement = await fs.open(work, output, { access: 'write', create: 'ifMissing', truncate: true });
  await replacement.close();
  verify((await fs.stat(work, output))?.size === 0, 'Truncate on open failed.');

  const log = 'append.bin';
  await rejects(fs.open(work, log, { append: true }), 'fs_not_found');
  await rejects(fs.open(work, log, { append: true, create: 'ifMissing', truncate: true }), 'forbidden');
  await rejects(fs.open(work, log, { append: true, access: 'read', create: 'ifMissing' }), 'forbidden');
  await rejects(fs.open('reference', 'readme.txt', { append: true }), 'forbidden');
  if (links) await rejects(fs.open(work, 'outside-link', { append: true }), 'forbidden');
  if (fifo) await rejects(fs.open(work, 'pipe', { append: true, create: 'ifMissing' }), 'fs_io');
  verify(await fs.stat(work, log) === null, 'A refused append open created a file.');

  const appendOnly = await fs.open(work, log, { append: true, create: 'ifMissing' });
  try {
    await appendOnly.write(Uint8Array.of(101, 102));
    await rejects(appendOnly.read(1), 'forbidden');
    await rejects(appendOnly.stat(), 'forbidden');
    await rejects(appendOnly.seek(0, 'end'), 'forbidden');
    await rejects(appendOnly.truncate(), 'forbidden');
    await rejects(fs.open(work, log, { append: true, create: 'exclusive' }), 'fs_io');

    const appendReader = await fs.open(work, log, { access: 'readWrite', append: true });
    try {
      await appendReader.seek(1);
      await appendOnly.seek(12345);
      const recordLength = 4096;
      const records = Array.from({ length: 16 }, (_, index) => new Uint8Array(recordLength).fill(index));
      await Promise.all(records.map((record, index) => (index % 2 ? appendOnly : appendReader).write(record)));
      verify(await appendOnly.seek(0, 'current') === 12345, 'An append changed the write-only cursor.');
      verify(await appendReader.seek(0, 'current') === 1, 'An append changed the read cursor.');
      verify(new Uint8Array(await appendReader.read(1))[0] === 102, 'An append changed the byte at the read cursor.');
      await rejects(appendReader.truncate(0), 'forbidden');

      const contents = new Uint8Array(await fs.readFile(work, log));
      verify(contents.length === 2 + records.length * recordLength && contents[0] === 101 && contents[1] === 102,
        'Concurrent appends lost existing bytes or changed the final length.');
      const seen = new Set();
      for (let start = 2; start < contents.length; start += recordLength) {
        const record = contents.subarray(start, start + recordLength);
        verify(record[0] < records.length && !seen.has(record[0]) && record.every(byte => byte === record[0]),
          'Concurrent append handles duplicated or interleaved a record.');
        seen.add(record[0]);
      }
    } finally { await appendReader.close(); }
  } finally { await appendOnly.close(); }
  await checkpoint('OK: native append handles, preserved cursors, concurrent writes and append permissions');

  const pinned = await Promise.all(Array.from({ length: 16 }, () => fs.open(work, 'large.bin')));
  try { await rejects(fs.open(work, 'large.bin'), 'fs_limit'); }
  finally { await Promise.all(pinned.map(handle => handle.close())); }
  await checkpoint('OK: chunked writes, random access, metadata, truncation, scalar limits and permissions');
  await fs.open(work, 'document-owned.bin');
  verify(!checkLease || await handleHeld(), 'The test file did not have an open descriptor before navigation.');
  location.replace('./index.html?check-retirement=1');
}

async function checkRetirement() {
  for (let attempt = 0; attempt < 50 && await handleHeld(); ++attempt)
    await new Promise(resolve => setTimeout(resolve, 50));
  verify(!await handleHeld(), 'A file descriptor survived document retirement.');
  await checkpoint('OK: retiring the document closed its file descriptors');
  await finish(null);
}

try {
  if (location.search.includes('check-retirement=1')) await checkRetirement();
  else await checkScopedFiles();
} catch (error) { await finish(String(error)); }
</script></body></html>
'@

$buildOptions = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($NativeAot) {
    $rid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
    $output = "$probe/publish"
    dotnet publish "$probe/FilesystemProbe.csproj" -c Release -m:1 -r $rid -p:PublishAot=true `
        -p:UseSharedCompilation=false -o $output -v:q @buildOptions
} else {
    $output = "$probe/bin/Release/net11.0"
    dotnet build "$probe/FilesystemProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @buildOptions
}
$fixture = Join-Path $output 'filesystem fixture'
New-Item -ItemType Directory -Path "$fixture/hidden", "$fixture/work" | Out-Null
Set-Content "$fixture/hidden/outside.txt" 'fixture'
New-Item -ItemType HardLink -Path "$fixture/work/shared.bin" -Target "$fixture/hidden/outside.txt" | Out-Null
$suffix = if ($IsWindows) { '.exe' } else { '' }
$options = @(
    if ($Chromium) { '--chromium' }
    if ($CheckIdle) { '--check-idle' }
)
Invoke-SharpiteSmoke "$output/FilesystemProbe$suffix" $options
