#Requires -Version 7.3
param([switch] $BuildOnly, [string] $RuntimeIdentifier, [string] $NativeAdapterDirectory)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root "artifacts/desktop-images-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$probe/frontend", "$probe/images" | Out-Null
$project = "$probe/DesktopImagesProbe.csproj"
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" $project
Set-Content "$probe/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Desktop image probe</title><script type="module" src="./check.js"></script>'
Set-Content "$probe/Program.cs" @'
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Sharpite;
using Sharpite.Samples;

const string ridArgument = "--expect-rid=";
var expectedRid = args.FirstOrDefault(value => value.StartsWith(ridArgument, StringComparison.Ordinal))?[ridArgument.Length..];
if (expectedRid is not null && RuntimeInformation.RuntimeIdentifier != expectedRid)
    throw new PlatformNotSupportedException($"Expected {expectedRid}, got {RuntimeInformation.RuntimeIdentifier}.");
const string folderArgument = "--images=";
var folder = args.Single(value => value.StartsWith(folderArgument, StringComparison.Ordinal))[folderArgument.Length..];
byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAAGklEQVR4nGPgkHBjSJn4ooGBU9KdOWP6h/8AKgAGHvoa5a8AAAAASUVORK5CYII=");
File.WriteAllBytes(Path.Combine(folder, "fixture.png"), png);
File.WriteAllBytes(Path.Combine(folder, "indexed.png"),
    Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAABAgMAAABmjvwnAAAACVBMVEUKFB4oMjxGUFoWrIR0AAAAAnRSTlMAgJsrThgAAAAKSURBVHicY5AAAAAaABktiPQ2AAAAAElFTkSuQmCC"));
byte[] ico = [0, 0, 1, 0, 1, 0, 2, 2, 0, 0, 1, 0, 32, 0, 0, 0, 0, 0, 22, 0, 0, 0, .. png];
BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(14), png.Length);
File.WriteAllBytes(Path.Combine(folder, "fixture.ico"), ico);

using var app = SharpiteApp.CreateBuilder(args)
    .Identity("org.sharpite.probe.images." + Guid.NewGuid().ToString("N"), "Desktop image probe")
    .CaptureFrontendErrors()
    .AddFileRoot("fixtures", folder)
    .MainWindow(window => window.AllowImageDecoding().AllowFileRoot("fixtures", FileRootAccess.Read))
    .Window("bytes-only", window => window.AllowImageDecoding().Navigate("/?bytes-only"))
    .Window("files-only", window => window.AllowFileRoot("fixtures", FileRootAccess.Read).Navigate("/?files-only"))
    .Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 45, error =>
{
    if (error is null)
    {
        Console.WriteLine("PASS: PNG and ICO decoded through scoped bytes and files, copied RGBA, streamed multiple chunks, and denied ungranted peers");
        Environment.ExitCode = 0;
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.WindowReady += window => Console.WriteLine($"Image probe native window ready: {window.Name}");
app.Error += error => smoke.Fail($"{error.Source} ({error.WindowName ?? "app"}): {error.Message}");
smoke.Begin("image decoding and independent window and file permissions");
app.Run();

/// <summary>Collects checks from the three local test windows.</summary>
public static class Probe
{
    private static int completed;
    internal static SmokeTest Smoke = null!;

    /// <summary>Records the last frontend step reached in each fixture window.</summary>
    [JsFunction]
    public static void ImageStage(string page, string stage) => Console.WriteLine($"Image probe {page}: {stage}");

    /// <summary>Marks one window's checks complete.</summary>
    [JsFunction]
    public static void Verified(string page)
    {
        int flag = page switch { "main" => 1, "bytes-only" => 2, "files-only" => 4, _ => 0 };
        if (flag == 0) throw new ArgumentException("Unexpected fixture page.");
        if ((Interlocked.Or(ref completed, flag) | flag) == 7) Smoke.Pass();
    }

    /// <summary>Reports a frontend test failure to the runner.</summary>
    [JsFunction]
    public static void Failed(string message) => Smoke.Fail(message);
}
'@
Set-Content "$probe/frontend/check.js" @'
import { desktop, failed, imageStage, verified } from '/sharpite/bindings.js';
const { image, fs } = desktop;
const page = location.search.slice(1) || 'main';
const expected = [8, 24, 70, 0, 100, 145, 232, 128, 9, 25, 71, 3, 104, 151, 240, 255];

function assertPixels(result) {
  const rgba = new Uint8Array(result.rgba);
  if (result.width !== 2 || result.height !== 2 || rgba.length !== expected.length ||
      !rgba.every((channel, index) => channel === expected[index])) throw new Error('Unexpected image pixels');
}

async function expectError(call, expected) {
  try { await call(); } catch (error) {
    if (error.message === expected) return;
    throw error;
  }
  throw new Error(`Expected ${expected}`);
}

async function verifyMultipleChunks() {
  const canvas = document.createElement('canvas');
  canvas.width = 513;
  canvas.height = 257;
  const context = canvas.getContext('2d');
  context.fillStyle = '#0b1725';
  context.fillRect(0, 0, canvas.width, canvas.height);
  await imageStage(page, 'encode large canvas');
  const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/png'));
  if (!blob) throw new Error('Could not generate the test PNG');
  await imageStage(page, 'decode large PNG');
  const decoded = await image.fromBytes(await blob.arrayBuffer());
  if (decoded.width !== 513 || decoded.height !== 257 || decoded.rgba.byteLength !== 513 * 257 * 4 ||
      !new Uint8Array(decoded.rgba).every((channel, index) => channel === [11, 23, 37, 255][index % 4]))
    throw new Error('Multi-chunk image lost pixels');
}

try {
  await imageStage(page, 'started');
  if (page === 'main') {
    await expectError(() => image.fromBytes(new Uint8Array([0, 1, 2])), 'invalid_image');
    await imageStage(page, 'decode scoped PNG and ICO files');
    assertPixels(await image.fromFile('fixtures', 'fixture.png'));
    assertPixels(await image.fromFile('fixtures', 'fixture.ico'));
    const indexed = await image.fromFile('fixtures', 'indexed.png');
    const palettePixels = [10, 20, 30, 0, 40, 50, 60, 128, 70, 80, 90, 255];
    if (indexed.width !== 3 || indexed.height !== 1 || indexed.rgba.byteLength !== palettePixels.length ||
        !new Uint8Array(indexed.rgba).every((channel, index) => channel === palettePixels[index]))
      throw new Error('Indexed PNG lost palette or transparency');
    const bytes = new Uint8Array(await fs.readFile('fixtures', 'fixture.png'));
    const padded = new Uint8Array(bytes.length + 2);
    padded.set(bytes, 1);
    assertPixels(await image.fromBytes(padded.subarray(1, padded.length - 1)));
    const raw = Uint8Array.from([0, ...expected, 0]);
    const copied = image.fromRgba(2, 2, raw.subarray(1, raw.length - 1));
    raw.fill(0);
    assertPixels(copied);
    await expectError(() => image.fromFile('missing-root', 'fixture.png'), 'forbidden');
    await verifyMultipleChunks();
  } else if (page === 'bytes-only') {
    await expectError(() => image.fromFile('fixtures', 'fixture.png'), 'forbidden');
  } else {
    const bytes = await fs.readFile('fixtures', 'fixture.png');
    await expectError(() => image.fromBytes(bytes), 'forbidden');
    await expectError(() => image.fromFile('fixtures', 'fixture.png'), 'forbidden');
  }
  await imageStage(page, 'verified');
  await verified(page);
} catch (error) {
  await failed(`${page}: ${String(error?.stack ?? error)}`);
}
'@
$output = "$probe/published"
$publish = @(if ($RuntimeIdentifier) { '-r'; $RuntimeIdentifier; '--self-contained'; 'true' })
if ($NativeAdapterDirectory) { $publish += "-p:_SpNative=$((Resolve-Path -LiteralPath $NativeAdapterDirectory).Path)" }
dotnet publish $project -c Release -o $output -m:1 -p:UseSharedCompilation=false -v:q @publish
$suffix = if ($RuntimeIdentifier) { if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } } elseif ($IsWindows) { '.exe' }
$exe = "$output/DesktopImagesProbe$suffix"
if ($BuildOnly) { $exe; return }
$arguments = @("--images=$probe/images"; if ($RuntimeIdentifier) { "--expect-rid=$RuntimeIdentifier" })
Invoke-SharpiteSmoke $exe $arguments -Environment @{ WEBVIEW2_USER_DATA_FOLDER = "$probe/webview" } -TimeoutSeconds 75
