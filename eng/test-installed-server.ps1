#Requires -Version 7.3
param([Parameter(Mandatory)] [string] $Project, [Parameter(Mandatory)] [string] $Version)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = (Resolve-Path -LiteralPath $Project).Path
$scratch = "$root/artifacts/installed-server-$([Guid]::NewGuid().ToString('N'))"
$env:NUGET_PACKAGES = "${scratch}-cache"
New-Item -ItemType Directory -Path "$scratch/backend", "$scratch/frontend" | Out-Null
Set-Content "$scratch/Directory.Build.props" '<Project />'
Copy-Item "$(Split-Path $source -Parent)/NuGet.Config" "$scratch/NuGet.Config"
$definition = Get-ChildItem -LiteralPath $source -Filter '*.csproj' -File | Select-Object -First 1
if (!$definition) { throw 'Starter project not found.' }
[xml] $projectXml = Get-Content -LiteralPath $definition.FullName -Raw
$group = $projectXml.CreateElement('ItemGroup')
$reference = $projectXml.CreateElement('PackageReference')
$reference.SetAttribute('Include', 'Sharpite.WebHost')
$reference.SetAttribute('Version', $Version)
[void] $group.AppendChild($reference)
[void] $projectXml.Project.AppendChild($group)
$projectXml.Save("$scratch/Consumer.csproj")
Set-Content "$scratch/frontend/index.html" '<!doctype html><meta charset="utf-8"><title>Server smoke</title><script src="/_sharpite/browser.js"></script><script type="module" src="/verify.js"></script>'
Set-Content "$scratch/frontend/verify.js" @'
import { greeting, events } from '/sharpite/bindings.js';
try {
  const changed = new Promise((resolve, reject) => {
    events.changed.once(value => resolve(value.value));
    setTimeout(() => reject(new Error('event timeout')), 10000);
  });
  const result = await greeting.hello();
  if (result !== 'hello smoke-user' || await changed !== result) throw new Error('call or event failed');
  const denied = await greeting.hidden().then(() => false, error => error.message === 'forbidden');
  if (!denied) throw new Error('grant was not enforced');
  document.title = 'SHARPITE_BROWSER_PASS';
} catch {
  document.title = 'SHARPITE_BROWSER_FAIL';
}
'@
Set-Content "$scratch/backend/Program.cs" @'
using System.Net;
using System.Diagnostics;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sharpite;

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var token = deadline.Token;
var credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
WebApplication? server = null;
Uri? origin = null;
for (var attempt = 0; attempt < 10; attempt++)
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    origin = new Uri($"http://127.0.0.1:{port}");
    var host = WebApplication.CreateBuilder([]);
    host.Logging.ClearProviders();
    host.WebHost.UseUrls(origin.ToString());
    host.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
    host.Services.AddAuthorization();
    host.Services.AddSingleton(new Credential(credential));
    var shared = SharpiteApp.CreateBuilder([]).Expose<Greeting, Greeting>();
    host.Services.AddSharpiteServer(shared, origin, "greeting.hello", "greeting.wait", "changed");
    server = host.Build();
    server.UseAuthentication();
    server.UseAuthorization();
    server.MapSharpite();
    try { await server.StartAsync(token); break; }
    catch (IOException) when (attempt < 9) { await server.DisposeAsync(); server = null; }
}
if (server is null || origin is null) throw new Exception("Server did not start.");
await using (server)
{
    using var http = new HttpClient { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(10) };
    foreach (var path in new[] { "/", "/_sharpite/browser.js" })
    {
        using var denied = await http.GetAsync(path, token);
        Check(denied.StatusCode == HttpStatusCode.Unauthorized, $"Unauthenticated {path} was not rejected.");
    }
    http.DefaultRequestHeaders.Add("X-Smoke-Auth", credential);
    using (var page = await http.GetAsync("/", token)) Check(page.IsSuccessStatusCode, "Authenticated page failed.");
    using (var wrongHost = new HttpRequestMessage(HttpMethod.Get, "/"))
    {
        wrongHost.Headers.Host = "localhost.invalid";
        using var rejected = await http.SendAsync(wrongHost, token);
        Check(rejected.StatusCode == HttpStatusCode.Forbidden, "Unexpected Host was accepted.");
    }
    using (var bridge = await http.GetAsync("/_sharpite/browser.js", token))
        Check(bridge.IsSuccessStatusCode && (await bridge.Content.ReadAsStringAsync(token)).Length > 0, "Authenticated bridge failed.");
    if (OperatingSystem.IsLinux())
    {
        var executable = Environment.GetEnvironmentVariable("SHARPITE_BROWSER_HELPER") ?? throw new Exception("Missing browser helper.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        start.Environment["SHARPITE_TEST_CREDENTIAL"] = credential;
        start.Environment["SHARPITE_TEST_ORIGIN"] = origin.ToString();
        using var browser = Process.Start(start) ?? throw new Exception("Browser helper did not start.");
        try { await browser.WaitForExitAsync(token); }
        catch { if (!browser.HasExited) browser.Kill(entireProcessTree: true); throw; }
        Check(browser.ExitCode == 0, "Real browser client failed.");
    }
    var socketUri = new UriBuilder(origin) { Scheme = "ws", Path = "/_sharpite/socket" }.Uri;
    using (var anonymous = new ClientWebSocket())
    {
        anonymous.Options.SetRequestHeader("Origin", origin.GetLeftPart(UriPartial.Authority));
        var rejected = false;
        try { await anonymous.ConnectAsync(socketUri, token); }
        catch (WebSocketException) { rejected = true; }
        Check(rejected, "Unauthenticated socket was accepted.");
    }
    using (var wrong = new ClientWebSocket())
    {
        wrong.Options.SetRequestHeader("X-Smoke-Auth", credential);
        wrong.Options.SetRequestHeader("Origin", "http://localhost.invalid");
        var rejected = false;
        try { await wrong.ConnectAsync(socketUri, token); }
        catch (WebSocketException) { rejected = true; }
        Check(rejected, "Cross-origin socket was accepted.");
    }
    using (var clean = new ClientWebSocket())
    {
        clean.Options.SetRequestHeader("X-Smoke-Auth", credential);
        clean.Options.SetRequestHeader("Origin", origin.GetLeftPart(UriPartial.Authority));
        await clean.ConnectAsync(socketUri, token);
        await Send(clean, new { kind = "hello", name = "", documentId = "clean", secret = "" }, token);
        await clean.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
        Check(clean.State == WebSocketState.Closed && clean.CloseStatus == WebSocketCloseStatus.NormalClosure,
            "Client-initiated close handshake failed.");
    }
    using var socket = new ClientWebSocket();
    socket.Options.SetRequestHeader("X-Smoke-Auth", credential);
    socket.Options.SetRequestHeader("Origin", origin.GetLeftPart(UriPartial.Authority));
    await socket.ConnectAsync(socketUri, token);
    await Send(socket, new { kind = "hello", name = "", documentId = "smoke", secret = "" }, token);
    await Send(socket, new { kind = "subscribe", name = "changed", documentId = "smoke", secret = "" }, token);
    await Send(socket, new { kind = "invoke", name = "greeting.hello", id = 1, data = Array.Empty<object>(), documentId = "smoke", secret = "" }, token);
    var gotReply = false;
    var gotEvent = false;
    while (!gotReply || !gotEvent)
    {
        using var message = await Receive(socket, token);
        var value = message.RootElement;
        var kind = value.GetProperty("kind").GetString();
        if (kind == "reply" && value.GetProperty("id").GetInt32() == 1)
        {
            Check(value.GetProperty("data").GetString() == "hello smoke-user", "Wrong generated service result or user.");
            gotReply = true;
        }
        if (kind == "event" && value.GetProperty("name").GetString() == "changed")
        {
            Check(value.GetProperty("data").GetProperty("value").GetString() == "hello smoke-user", "Wrong event payload.");
            gotEvent = true;
        }
    }
    await Send(socket, new { kind = "invoke", name = "greeting.hidden", id = 2, data = Array.Empty<object>(), documentId = "smoke", secret = "" }, token);
    using (var denied = await Receive(socket, token))
        Check(denied.RootElement.GetProperty("error").GetString() == "forbidden", "Non-allowlisted invocation was accepted.");
    await Send(socket, new { kind = "invoke", name = "greeting.wait", id = 3, data = Array.Empty<object>(), documentId = "smoke", secret = "" }, token);
    using (var started = await Receive(socket, token))
        Check(started.RootElement.GetProperty("data").GetProperty("value").GetString() == "waiting", "Long-running call did not start.");
    await server.StopAsync(token);
    Check(Greeting.Cancelled, "Shutdown did not cancel the active invocation.");
    var buffer = new byte[1024];
    try { var closed = await socket.ReceiveAsync(buffer, token); Check(closed.MessageType == WebSocketMessageType.Close, "Socket survived shutdown."); }
    catch (WebSocketException) { }
}
Console.WriteLine("PASS: installed authenticated server, generated calls and events, grants and shutdown");

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static async Task Send(ClientWebSocket socket, object value, CancellationToken token) =>
    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value), WebSocketMessageType.Text, true, token);
static async Task<JsonDocument> Receive(ClientWebSocket socket, CancellationToken token)
{
    using var stream = new MemoryStream();
    var buffer = new byte[4096];
    ValueWebSocketReceiveResult result;
    do
    {
        result = await socket.ReceiveAsync(buffer.AsMemory(), token);
        if (result.MessageType != WebSocketMessageType.Text) throw new Exception("Unexpected socket close or message.");
        stream.Write(buffer, 0, result.Count);
    } while (!result.EndOfMessage);
    return JsonDocument.Parse(stream.ToArray());
}
public sealed record Credential(string Value);
public sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, Credential credential)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers["X-Smoke-Auth"] != credential.Value && Request.Cookies["sharpite_smoke"] != credential.Value)
            return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "smoke-user")], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
public sealed record Changed(string Value) : IEvent;
public sealed class Greeting(BrowserClient client)
{
    public static bool Cancelled { get; private set; }
    public string Hello()
    {
        var value = "hello " + client.User.Identity?.Name;
        client.Emit(new Changed(value));
        return value;
    }
    public string Hidden() => "must not be accessible";
    public async Task Wait(CancellationToken cancellationToken)
    {
        client.Emit(new Changed("waiting"));
        try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
        finally { Cancelled = cancellationToken.IsCancellationRequested; }
    }
}
'@
if ($IsLinux) {
    $flags = @(pkg-config --cflags --libs gtk+-3.0 webkit2gtk-4.1) -split '\s+' | Where-Object { $_ }
    $env:SHARPITE_BROWSER_HELPER = "$scratch/browser-client"
    cc "$root/tests/native/browser-client.c" -o $env:SHARPITE_BROWSER_HELPER @flags
}
dotnet build "$scratch/Consumer.csproj" -c Release --configfile "$scratch/NuGet.Config" -p:UseSharedCompilation=false
$declarations = Get-Content "$scratch/obj/Sharpite/types/bindings.d.ts" -Raw
if (!$declarations.Contains('greeting') -or !$declarations.Contains('changed')) { throw 'Missing generated service or event declarations.' }
if ($declarations.Contains('sharpiteAutomation')) { throw 'Release bindings unexpectedly expose automation.' }
dotnet "$scratch/bin/Release/net11.0/Consumer.dll"
