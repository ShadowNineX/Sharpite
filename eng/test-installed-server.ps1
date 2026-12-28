#Requires -Version 7.3
param([Parameter(Mandatory)] [string] $Project, [Parameter(Mandatory)] [string] $Version, [switch] $WindowsX86, [switch] $Https)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($WindowsX86 -and !$IsWindows) { throw '-WindowsX86 requires Windows.' }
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
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sharpite;

if (args.Contains("--expect-x86") &&
    (RuntimeInformation.ProcessArchitecture != Architecture.X86 || RuntimeInformation.RuntimeIdentifier != "win-x86"))
    throw new PlatformNotSupportedException($"Expected a win-x86 server process, got {RuntimeInformation.RuntimeIdentifier}.");

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var token = deadline.Token;
var credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var useHttps = args.Contains("--https");
(X509Certificate2? Authority, X509Certificate2? Server) certificates = useHttps ? CreateServerCertificates() : default;
using var authority = certificates.Authority;
using var certificate = certificates.Server;
WebApplication? server = null;
Uri? origin = null;
for (var attempt = 0; attempt < 10; attempt++)
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    origin = new UriBuilder(useHttps ? "https" : "http", IPAddress.Loopback.ToString(), port).Uri;
    var host = WebApplication.CreateBuilder([]);
    host.Logging.ClearProviders();
    if (certificate is null) host.WebHost.UseUrls(origin.ToString());
    else host.WebHost.ConfigureKestrel(options =>
    {
        options.Configure(new ConfigurationBuilder().Build());
        options.Listen(IPAddress.Loopback, port, listen => listen.UseHttps(certificate));
    });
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
    using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
    if (authority is not null && certificate is not null)
    {
        handler.SslOptions.CertificateChainPolicy = new()
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            CustomTrustStore = { authority },
            RevocationMode = X509RevocationMode.NoCheck
        };
        var expectedCertificate = certificate.RawData;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, peer, _, errors) =>
            errors == SslPolicyErrors.None && peer is not null &&
            peer.GetRawCertData().AsSpan().SequenceEqual(expectedCertificate);

        using var untrusted = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        var rejected = false;
        try { using var unexpected = await untrusted.GetAsync(origin, token); }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            rejected = true;
        }
        Check(rejected, "The fixture certificate was accepted without scoped trust.");
    }

    using var http = new HttpClient(handler, disposeHandler: false) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(10) };
    using var socketTransport = new HttpMessageInvoker(handler, disposeHandler: false);
    foreach (var path in new[] { "/", "/_sharpite/browser.js" })
    {
        using var denied = await http.GetAsync(path, token);
        Check(denied.StatusCode == HttpStatusCode.Unauthorized, $"Unauthenticated {path} was not rejected.");
    }
    http.DefaultRequestHeaders.Add("X-Smoke-Auth", credential);
    using (var page = await http.GetAsync("/", token)) Check(page.IsSuccessStatusCode, "Authenticated page failed.");
    using (var wrongHost = new HttpRequestMessage(HttpMethod.Get, "/"))
    {
        // Keep TLS identity unchanged and test the HTTP Host check with a missing port.
        wrongHost.Headers.Host = useHttps ? origin.Host : "localhost.invalid";
        using var rejected = await http.SendAsync(wrongHost, token);
        Check(rejected.StatusCode == HttpStatusCode.Forbidden, "Unexpected Host was accepted.");
    }
    using (var bridge = await http.GetAsync("/_sharpite/browser.js", token))
        Check(bridge.IsSuccessStatusCode && (await bridge.Content.ReadAsStringAsync(token)).Length > 0, "Authenticated bridge failed.");
    if (OperatingSystem.IsLinux() && !useHttps)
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
    var socketUri = new UriBuilder(origin) { Scheme = useHttps ? "wss" : "ws", Path = "/_sharpite/socket" }.Uri;
    using (var anonymous = new ClientWebSocket())
    {
        anonymous.Options.SetRequestHeader("Origin", origin.GetLeftPart(UriPartial.Authority));
        anonymous.Options.CollectHttpResponseDetails = true;
        var rejected = false;
        try { await anonymous.ConnectAsync(socketUri, socketTransport, token); }
        catch (WebSocketException) when (anonymous.HttpStatusCode == HttpStatusCode.Unauthorized) { rejected = true; }
        Check(rejected, "Unauthenticated socket was accepted.");
    }
    using (var wrong = new ClientWebSocket())
    {
        wrong.Options.SetRequestHeader("X-Smoke-Auth", credential);
        wrong.Options.SetRequestHeader("Origin", "http://localhost.invalid");
        wrong.Options.CollectHttpResponseDetails = true;
        var rejected = false;
        try { await wrong.ConnectAsync(socketUri, socketTransport, token); }
        catch (WebSocketException) when (wrong.HttpStatusCode == HttpStatusCode.Forbidden) { rejected = true; }
        Check(rejected, "Cross-origin socket was accepted.");
    }
    using (var clean = new ClientWebSocket())
    {
        clean.Options.SetRequestHeader("X-Smoke-Auth", credential);
        clean.Options.SetRequestHeader("Origin", origin.GetLeftPart(UriPartial.Authority));
        await clean.ConnectAsync(socketUri, socketTransport, token);
        await Send(clean, new { kind = "hello", name = "", documentId = "clean", secret = "" }, token);
        await clean.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
        Check(clean.State == WebSocketState.Closed && clean.CloseStatus == WebSocketCloseStatus.NormalClosure,
            "Client-initiated close handshake failed.");
    }
    using var socket = new ClientWebSocket();
    socket.Options.SetRequestHeader("X-Smoke-Auth", credential);
    socket.Options.SetRequestHeader("Origin", origin.GetLeftPart(UriPartial.Authority));
    await socket.ConnectAsync(socketUri, socketTransport, token);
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
Console.WriteLine(useHttps
    ? "PASS: installed HTTPS and WSS server, scoped certificate trust, authentication, grants and shutdown"
    : "PASS: installed authenticated server, generated calls and events, grants and shutdown");

static (X509Certificate2 Authority, X509Certificate2 Server) CreateServerCertificates()
{
    using var authorityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var now = DateTimeOffset.UtcNow;
    var authorityRequest = new CertificateRequest("CN=Sharpite disposable server fixture root", authorityKey, HashAlgorithmName.SHA256);
    authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
    authorityRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
    var authority = authorityRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
    try
    {
        var serverRequest = new CertificateRequest("CN=Sharpite disposable server fixture", serverKey, HashAlgorithmName.SHA256);
        var identity = new SubjectAlternativeNameBuilder();
        identity.AddIpAddress(IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(identity.Build());
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var issued = serverRequest.Create(authority, now.AddMinutes(-5), now.AddMinutes(30), RandomNumberGenerator.GetBytes(16));
        using var joined = issued.CopyWithPrivateKey(serverKey);
        var pkcs12 = joined.Export(X509ContentType.Pkcs12);
        try
        {
            // Schannel needs a temporary user key container. No certificate is installed.
            var storage = OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;
            return (authority, X509CertificateLoader.LoadPkcs12(pkcs12, null, storage));
        }
        finally { CryptographicOperations.ZeroMemory(pkcs12); }
    }
    catch
    {
        authority.Dispose();
        throw;
    }
}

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
if ($IsLinux -and !$Https) {
    $env:SHARPITE_BROWSER_HELPER = "$scratch/browser-client"
    sh "$root/rust/linux-fixture.sh" $env:SHARPITE_BROWSER_HELPER
}
if ($WindowsX86) {
    dotnet publish "$scratch/Consumer.csproj" -r win-x86 -c Release --self-contained true -o "$scratch/published" --configfile "$scratch/NuGet.Config" -p:UseSharedCompilation=false
} else {
    dotnet build "$scratch/Consumer.csproj" -c Release --configfile "$scratch/NuGet.Config" -p:UseSharedCompilation=false
}
$declarations = Get-Content "$scratch/obj/Sharpite/types/bindings.d.ts" -Raw
if (!$declarations.Contains('greeting') -or !$declarations.Contains('changed')) { throw 'Missing generated service or event declarations.' }
if ($declarations.Contains('sharpiteAutomation')) { throw 'Release bindings unexpectedly expose automation.' }
$mode = @(if ($Https) { '--https' })
if ($WindowsX86) {
    . "$root/eng/smoke.ps1"
    Invoke-SharpiteSmoke "$scratch/published/Consumer.exe" (@('--expect-x86') + $mode)
} else {
    dotnet "$scratch/bin/Release/net11.0/Consumer.dll" @mode
}
