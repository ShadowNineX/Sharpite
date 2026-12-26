#Requires -Version 7.3
param([switch] $Chromium, [switch] $PublishAot, [switch] $BuildOnly,
    [string] $RuntimeIdentifier = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/smoke.ps1"
$root = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $root ('artifacts/http-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$probe/frontend" | Out-Null
Copy-Item "$root/samples/Sharpite.Demo/Sharpite.Demo.csproj" "$probe/HttpProbe.csproj"
Set-Content "$probe/Program.cs" @'
using System.Net;
using System.Net.Sockets;
using System.Text;
using Sharpite;
using Sharpite.Samples;

using var stop = new CancellationTokenSource();
using var local = new TcpListener(IPAddress.Loopback, 0);
using var other = new TcpListener(IPAddress.Loopback, 0);
using var proxy = new TcpListener(IPAddress.Loopback, 0);
local.Start();
other.Start();
proxy.Start();
Probe.Local = $"http://127.0.0.1:{((IPEndPoint)local.LocalEndpoint).Port}";
Probe.Other = $"http://127.0.0.1:{((IPEndPoint)other.LocalEndpoint).Port}";
var proxyOrigin = $"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}";
var files = Path.Combine(AppContext.BaseDirectory, "transfer fixture " + Guid.NewGuid().ToString("N"));
var source = Directory.CreateDirectory(Path.Combine(files, "read-only")).FullName;
Probe.Output = Directory.CreateDirectory(Path.Combine(files, "write-only")).FullName;
File.WriteAllBytes(Path.Combine(source, "source.bin"), Probe.TransferBytes);
File.WriteAllBytes(Path.Combine(source, "empty.bin"), []);
File.WriteAllText(Path.Combine(Probe.Output, "preserved.txt"), "keep this file");
File.WriteAllText(Path.Combine(Probe.Output, "download.bin"), "replace this file");

var builder = SharpiteApp.CreateBuilder(args).Identity("org.sharpite.probe.http." + Guid.NewGuid().ToString("N"), "HTTP probe")
    .AddFileRoot("source", source).AddFileRoot("target", Probe.Output)
    .CaptureFrontendErrors().MainWindow(w => w.Profile("http")
        .AllowHttp(Probe.Local + "/api/").DenyHttp(Probe.Local + "/api/private/")
        .AllowHttp(Probe.Local + "/readonly", "GET").AllowHttp(Probe.Other + "/report", "GET")
        .AllowHttp("http://proxy-target.invalid/").DenyHttp("http://proxy-target.invalid/private")
        .AllowHttpProxy("test", proxyOrigin)
        .AllowHttp(Probe.Other + "/upload", "PUT")
        .AllowFileRoot("source", FileRootAccess.Read).AllowFileRoot("target", FileRootAccess.Write)
        .AllowFileTransfers(FileTransferAccess.Upload | FileTransferAccess.Download));
if (args.Contains("--chromium")) builder.UseBackend(WebViewBackend.Chromium);
using var app = builder.Build();
Environment.ExitCode = 1;
using var smoke = new SmokeTest(TimeProvider.System, 90, error =>
{
    if (error is null)
    {
        Environment.ExitCode = 0;
        Console.WriteLine("PASS: scoped HTTP, large file transfers, redirect replay, progress, cancellation and atomic downloads");
    }
    else Console.Error.WriteLine(error);
    app.Quit();
});
Probe.Smoke = smoke;
app.Error += error => smoke.Fail($"{error.Source}: {error.Message}");
app.WindowReady += _ => smoke.Begin("the scoped HTTP checks");
var servers = Task.WhenAll(Serve(local, false), Serve(other, true), ServeProxy());
try { app.Run(); }
finally { stop.Cancel(); servers.GetAwaiter().GetResult(); }

async Task ServeProxy()
{
    try
    {
        while (!stop.IsCancellationRequested)
        {
            using var client = await proxy.AcceptTcpClientAsync(stop.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var line = await reader.ReadLineAsync(stop.Token);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stop.Token))) { }
            if (line != "GET http://proxy-target.invalid/test HTTP/1.1") throw new InvalidOperationException("Unexpected proxy request.");
            await stream.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), stop.Token);
        }
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    catch (Exception ex) { smoke.Fail($"Proxy server failed: {ex.Message}"); }
}

async Task Serve(TcpListener listener, bool alternate)
{
    try
    {
        while (!stop.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(stop.Token);
            using var stream = client.GetStream();
            await Reply(stream, alternate, stop.Token);
        }
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    catch (Exception ex) { smoke.Fail($"Loopback server failed: {ex.Message}"); }
}

static async Task Reply(NetworkStream stream, bool alternate, CancellationToken token)
{
    using var header = new MemoryStream();
    var next = new byte[1];
    var suffix = 0u;
    while (header.Length < 16384)
    {
        if (await stream.ReadAsync(next, token) == 0) return;
        header.WriteByte(next[0]);
        suffix = (suffix << 8) | next[0];
        if (suffix == 0x0d0a0d0a) break;
    }
    var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
    var start = lines[0].Split(' ');
    var method = start[0];
    var target = start[1];
    var size = Array.Find(lines, line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
    var length = size is null ? 0 : int.Parse(size[15..].Trim());
    if (!alternate && target == "/api/cancel-upload" && method == "PUT")
    {
        var buffer = new byte[65536];
        var received = 0;
        try
        {
            while (received < length && await stream.ReadAsync(buffer, token) is var n and > 0) received += n;
        }
        catch (IOException) { }
        Probe.UploadCancelled.TrySetResult(received < length);
        return;
    }

    var body = new byte[length];
    await stream.ReadExactlyAsync(body, token);
    var hasAuthorization = lines.Any(line => line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase));

    if (alternate && target == "/report" && method == "GET")
        await Send(stream, "200 OK", Encoding.UTF8.GetBytes(hasAuthorization ? "unexpected authorization" : "clean"), null, token);
    else if (!alternate && target == "/api/data" && method == "GET")
        await Send(stream, "201 Created", "response from host"u8.ToArray(), "X-Probe: yes\r\nSet-Cookie: fixture=private\r\n", token);
    else if (!alternate && target == "/api/echo" && method == "POST")
        await Send(stream, "200 OK", body, null, token);
    else if (!alternate && target == "/api/replay" && method == "POST")
        await Send(stream, "307 Temporary Redirect", [], "Location: /api/echo\r\n", token);
    else if (!alternate && target == "/api/to-get" && method == "POST")
        await Send(stream, "303 See Other", [], "Location: /api/data\r\n", token);
    else if (!alternate && target == "/api/redirect" && method == "GET")
        await Send(stream, "302 Found", [], "Location: /api/data\r\n", token);
    else if (!alternate && target == "/api/redirect-twice" && method == "GET")
        await Send(stream, "302 Found", [], "Location: /api/redirect\r\n", token);
    else if (!alternate && target == "/api/redirect-denied" && method == "GET")
        await Send(stream, "302 Found", [], "Location: /api/private/data\r\n", token);
    else if (!alternate && target == "/api/denied" && method == "GET")
        await Send(stream, "302 Found", [], "Location: /api/private/data\r\n", token);
    else if (!alternate && target == "/api/file-replay" && method == "PUT" && body.AsSpan().SequenceEqual(Probe.TransferBytes))
        await Send(stream, "307 Temporary Redirect", [], "Location: /api/file-upload\r\n", token);
    else if (!alternate && target == "/api/file-upload" && method == "PUT" && body.AsSpan().SequenceEqual(Probe.TransferBytes)
        && lines.Any(line => line.Equals("Content-Type: application/octet-stream", StringComparison.OrdinalIgnoreCase)))
        await Send(stream, "201 Created", [99, 97, 102, 233], "Content-Type: text/plain; charset=iso-8859-1\r\n", token);
    else if (!alternate && target == "/api/cross-file" && method == "PUT" && body.AsSpan().SequenceEqual(Probe.TransferBytes))
        await Send(stream, "307 Temporary Redirect", [], $"Location: {Probe.Other}/upload\r\n", token);
    else if (!alternate && target == "/api/empty-file" && method == "PATCH" && body.Length == 0)
        await Send(stream, "204 No Content", [], null, token);
    else if (!alternate && target == "/api/file-export" && method == "POST" && body.AsSpan().SequenceEqual("query"u8))
        await Send(stream, "200 OK", Probe.TransferBytes, null, token);
    else if (!alternate && target == "/api/file-unknown" && method == "GET")
    {
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
        await stream.WriteAsync(Probe.TransferBytes.AsMemory(0, Probe.ShortLength), token);
    }
    else if (!alternate && target == "/api/file-truncated" && method == "GET")
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 16\r\nConnection: close\r\n\r\nstarted"u8.ToArray(), token);
    else if (!alternate && (target is "/api/cancel-download" or "/api/retire-download") && method == "GET")
    {
        var closed = target == "/api/cancel-download" ? Probe.DownloadCancelled : Probe.DownloadRetired;
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 16\r\nConnection: close\r\n\r\nstarted"u8.ToArray(), token);
        try { if (await stream.ReadAsync(next, token) == 0) closed.TrySetResult(); }
        catch (IOException) { closed.TrySetResult(); }
    }
    else if (!alternate && target == "/api/alternate" && method == "GET" && hasAuthorization)
        await Send(stream, "302 Found", [], $"Location: {Probe.Other}/report\r\n", token);
    else if (!alternate && target == "/api/slow" && method == "GET")
    {
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 16\r\nConnection: close\r\n\r\nstarted"u8.ToArray(), token);
        try { if (await stream.ReadAsync(next, token) == 0) Probe.Disconnected.TrySetResult(); }
        catch (IOException) { Probe.Disconnected.TrySetResult(); }
    }
    else if (!alternate && target == "/readonly" && method == "GET")
        await Send(stream, "404 Not Found", "ordinary response status"u8.ToArray(), null, token);
    else throw new InvalidOperationException("The server received an unexpected request.");
}

static async Task Send(NetworkStream stream, string status, byte[] body, string? headers, CancellationToken token)
{
    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n{headers}\r\n"), token);
    await stream.WriteAsync(body, token);
}

/// <summary>Exposes the endpoints in this disposable loopback probe.</summary>
public static class Probe
{
    internal static string Local = "", Other = "";
    internal static string Output = "";
    internal static SmokeTest Smoke = null!;
    internal const int ShortLength = 180123;
    internal static readonly byte[] TransferBytes = Enumerable.Range(0, (17 << 20) + 983).Select(i => (byte)(i % 251)).ToArray();
    internal static readonly TaskCompletionSource Disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly TaskCompletionSource<bool> UploadCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly TaskCompletionSource DownloadCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly TaskCompletionSource DownloadRetired = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Returns the two test HTTP origins.</summary>
    [JsFunction] public static string[] Origins() => [Local, Other];
    /// <summary>Chooses a byte count that exercises the active transport.</summary>
    [JsFunction] public static int UploadSize() => OperatingSystem.IsMacOS() ? 240123 : 640123;
    /// <summary>Waits for the cancelled socket to disconnect.</summary>
    [JsFunction] public static Task WaitForDisconnect(CancellationToken cancellationToken) => Disconnected.Task.WaitAsync(cancellationToken);
    /// <summary>Returns the two file sizes in the loopback fixture.</summary>
    [JsFunction] public static int[] TransferSizes() => [TransferBytes.Length, ShortLength];
    /// <summary>Checks that both cancelled transfers disconnected and that the upload stopped early.</summary>
    [JsFunction] public static async Task<bool> WaitForTransferCancellation(CancellationToken token)
    {
        await DownloadCancelled.Task.WaitAsync(token);
        return await UploadCancelled.Task.WaitAsync(token);
    }
    /// <summary>Waits for the retired document's download to disconnect.</summary>
    [JsFunction] public static Task WaitForRetirement(CancellationToken token) => DownloadRetired.Task.WaitAsync(token);
    /// <summary>Verifies complete files and that the failed and cancelled downloads kept the original.</summary>
    [JsFunction] public static bool VerifyFiles() =>
        File.ReadAllBytes(Path.Combine(Output, "download.bin")).AsSpan().SequenceEqual(TransferBytes) &&
        File.ReadAllBytes(Path.Combine(Output, "unknown.bin")).AsSpan().SequenceEqual(TransferBytes.AsSpan(0, ShortLength)) &&
        File.ReadAllText(Path.Combine(Output, "preserved.txt")) == "keep this file" &&
        File.ReadAllText(Path.Combine(Output, "parallel.txt")) == "still writable" &&
        !Directory.EnumerateFiles(Output, ".sharpite-file-*").Any();
    /// <summary>Reports the frontend test result.</summary>
    [JsFunction] public static void Finish(string? error) { if (error is null) Smoke.Pass(); else Smoke.Fail(error); }
}
'@
Set-Content "$probe/frontend/index.html" @'
<!DOCTYPE html><html><head><meta charset="utf-8"></head><body>Sharpite HTTP probe<script type="module">
import {desktop, finish, origins, transferSizes, uploadSize, waitForDisconnect, waitForTransferCancellation} from "./sharpite/bindings.js";
async function rejected(request, expected) {
  try { await request; } catch (error) { if (!expected || expected === error.message || expected === error.name) return; throw error; }
  throw new Error("Expected the request to fail.");
}
const forbidden = request => rejected(request, "forbidden");
try {
  const [origin, other] = await origins();
  const http = desktop.http;
  await forbidden(http.fetch("http://proxy-target.invalid/test", {proxy: "unknown"}));
  await forbidden(http.fetch("http://proxy-target.invalid/private", {proxy: "test"}));
  const proxied = await http.fetch("http://proxy-target.invalid/test", {proxy: "test", timeoutMs: 5000, connectTimeoutMs: 1000});
  if (proxied.status !== 204) throw new Error("Named proxy fetch failed.");
  await forbidden(http.fetch(origin + "/api/private/data"));
  await forbidden(http.fetch(origin + "/readonly", {method: "POST"}));
  await forbidden(http.fetch(other + "/outside"));
  await forbidden(http.fetch(origin + "/api/denied"));
  const redirected = await http.fetch(origin + "/api/redirect");
  if (redirected.status !== 201 || !redirected.redirected || redirected.url !== origin + "/api/data" ||
      redirected.headers.get("X-Probe") !== "yes" || redirected.headers.has("Set-Cookie") ||
      await redirected.text() !== "response from host") throw new Error("Unexpected redirected response.");
  const manual = await http.fetch(origin + "/api/redirect", {redirect: "manual"});
  if (manual.status !== 302 || manual.headers.get("Location") !== "/api/data" || await manual.text() !== "")
    throw new Error("Unexpected manual redirect response.");
  const noFollow = await http.fetch(origin + "/api/redirect", {maxRedirections: 0});
  if (noFollow.status !== 302 || noFollow.redirected || noFollow.headers.get("Location") !== "/api/data")
    throw new Error("Zero redirect limit did not return the redirect response.");
  if ((await http.fetch(origin + "/api/redirect", {maxRedirections: 1})).status !== 201)
    throw new Error("A permitted redirect was not followed.");
  await rejected(http.fetch(origin + "/api/redirect-twice", {maxRedirections: 1}));
  await forbidden(http.fetch(origin + "/api/redirect-denied", {maxRedirections: 1}));
  const cross = await http.fetch(origin + "/api/alternate", {headers: {Authorization: "Bearer local-test"}});
  if (cross.url !== other + "/report" || await cross.text() !== "clean") throw new Error("Redirect leaked request headers.");
  const ordinary = await http.fetch(origin + "/readonly");
  if (ordinary.ok || ordinary.status !== 404 || await ordinary.text() !== "ordinary response status")
    throw new Error("HTTP errors must retain the status and body.");
  const bytes = Uint8Array.from({length: await uploadSize()}, (_, index) => index % 251);
  const upload = await http.fetch(origin + "/api/replay", {method: "POST", body: bytes});
  const echo = new Uint8Array(await upload.arrayBuffer());
  if (!upload.redirected || echo.length !== bytes.length || !echo.every((value, index) => value === bytes[index]))
    throw new Error("Upload replay or download corrupted a byte.");
  const toGet = await http.fetch(origin + "/api/to-get", {method: "POST", body: "fixture"});
  if (toGet.status !== 201 || await toGet.text() !== "response from host") throw new Error("303 did not become GET.");
  const stop = new AbortController();
  const pending = await http.fetch(origin + "/api/slow", {signal: stop.signal});
  const reader = pending.body.getReader();
  if (new TextDecoder().decode((await reader.read()).value) !== "started") throw new Error("Expected a partial body.");
  const remaining = reader.read();
  stop.abort();
  try { await remaining; throw new Error("Abort completed without an error."); }
  catch (error) { if (error.name !== "AbortError") throw error; }
  await waitForDisconnect();

  const [large, short] = await transferSizes();
  const progress = new Map();
  const uploaded = await http.uploadFile("source", "source.bin", origin + "/api/file-replay", {
    method: "PUT", headers: {"Content-Type": "application/octet-stream"},
    onProgress: part => progress.set(part.attempt, (progress.get(part.attempt) ?? 0) + part.delta)
  });
  if (uploaded.status !== 201 || uploaded.bytes !== large || uploaded.responseText !== "café" ||
      uploaded.url !== origin + "/api/file-upload" || progress.get(1) !== large || progress.get(2) !== large)
    throw new Error("Unexpected upload replay result: " + JSON.stringify({ uploaded, attempts: [...progress] }));
  const empty = await http.uploadFile("source", "empty.bin", origin + "/api/empty-file", {method: "PATCH"});
  if (empty.bytes !== 0 || empty.status !== 204 || empty.responseText !== "") throw new Error("Empty file upload failed.");
  await forbidden(http.uploadFile("source", "source.bin", origin + "/api/cross-file", {method: "PUT"}));
  await forbidden(http.uploadFile("target", "preserved.txt", origin + "/api/file-upload", {method: "PUT"}));
  await forbidden(http.downloadFile("source", "outside.txt", origin + "/api/file-unknown"));
  await forbidden(http.downloadFile("target", "outside.txt", origin + "/api/denied"));

  let downloaded = 0;
  const saved = await http.downloadFile("target", "download.bin", origin + "/api/file-export", {
    body: "query", onProgress: part => {
      if (part.total !== large) throw new Error("Download lost its Content-Length.");
      downloaded += part.delta;
    }
  });
  if (downloaded !== large || saved.bytes !== large) throw new Error("Download progress lost bytes.");
  const unknown = await http.downloadFile("target", "unknown.bin", origin + "/api/file-unknown", {
    onProgress: part => { if (part.total !== null) throw new Error("Expected an unknown total."); }
  });
  if (unknown.bytes !== short) throw new Error("Unknown-length transfer lost bytes.");
  await rejected(http.downloadFile("target", "preserved.txt", origin + "/readonly"), "transfer_http_404");
  await rejected(http.downloadFile("target", "preserved.txt", origin + "/api/file-truncated"));
  await rejected(http.downloadFile("target", "preserved.txt", origin + "/api/file-unknown", {replace: false}));
  await rejected(http.downloadFile("target", "unused.txt", origin + "/api/file-export", {body: "x".repeat(512 * 1024 + 1)}), "binary_limit");

  const stopDownload = new AbortController();
  let write;
  await rejected(http.downloadFile("target", "preserved.txt", origin + "/api/cancel-download", {
    signal: stopDownload.signal, onProgress() {
      write ??= desktop.fs.writeTextFile("target", "parallel.txt", "still writable").finally(() => stopDownload.abort());
    }
  }), "AbortError");
  await write;
  const stopUpload = new AbortController();
  await rejected(http.uploadFile("source", "source.bin", origin + "/api/cancel-upload", {
    method: "PUT", signal: stopUpload.signal, onProgress() { stopUpload.abort(); }
  }), "AbortError");
  if (!await waitForTransferCancellation()) throw new Error("Cancellation left an upload running.");
  await http.downloadFile("target", "preserved.txt", origin + "/api/retire-download", {
    onProgress() { location.href = "/verify.html"; }
  });
  throw new Error("The previous document's download unexpectedly finished.");
} catch (error) { await finish(String(error)); }
</script></body></html>
'@
Set-Content "$probe/frontend/verify.html" @'
<!doctype html><meta charset="utf-8"><title>Verify HTTP transfer retirement</title>
<script type="module">
import { finish, verifyFiles, waitForRetirement } from "./sharpite/bindings.js";
try {
  await waitForRetirement();
  await finish(await verifyFiles() ? null : "A download changed an unexpected destination.");
} catch (error) { await finish(String(error)); }
</script>
'@

$buildOptions = @(if ($Chromium) { '-p:SharpiteBundleChromium=true' })
if ($PublishAot) { $buildOptions += '-p:PublishAot=true', '-p:JsonSerializerIsReflectionEnabledByDefault=false' }
if ($BuildOnly -or $PublishAot) {
    $output = "$probe/published"
    dotnet publish "$probe/HttpProbe.csproj" -c Release -r $RuntimeIdentifier --self-contained true -m:1 -p:UseSharedCompilation=false -v:q -o $output @buildOptions
} else {
    dotnet build "$probe/HttpProbe.csproj" -c Release -m:1 -p:UseSharedCompilation=false -v:q @buildOptions
    $output = "$probe/bin/Release/net11.0"
}
if ($BuildOnly) { $output; return }
$suffix = if ($IsWindows) { '.exe' } else { '' }
$options = @(if ($Chromium) { '--chromium' })
Invoke-SharpiteSmoke "$output/HttpProbe$suffix" $options -TimeoutSeconds 125
