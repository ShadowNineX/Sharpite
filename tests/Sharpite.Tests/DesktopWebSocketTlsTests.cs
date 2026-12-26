using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the production WebSocket transport against a local TLS server.</summary>
public sealed class DesktopWebSocketTlsTests
{
    /// <summary>A trusted local TLS connection carries a real WebSocket handshake, message and close.</summary>
    [Fact]
    public async Task TrustedWssRoundTripsThroughProductionTransport()
    {
        using var certificates = new Certificates();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var uri = Address(listener);
        var server = Serve(listener, certificates.Server, deadline.Token, echo: true);
        using var transport = TrustedTransport(certificates.Root);
        using var client = new DesktopWebSocket(transport);
        var rule = DesktopHttpRule.Parse(uri.AbsoluteUri, [], allowed: true, webSocket: true);
        DesktopWebSocketOpened opened;
        try { opened = await client.Connect("tls", new(uri.AbsoluteUri, [], []), [rule], BinaryAssets.MaxInline, deadline.Token); }
        catch { await server; throw; }
        Assert.Equal("tls", opened.Id);
        await client.SendText("hello over tls", deadline.Token);
        await using var messages = client.Receive(deadline.Token).GetAsyncEnumerator(deadline.Token);
        Assert.True(await messages.MoveNextAsync());
        Assert.Equal("hello over tls", messages.Current.Json.GetString());
        Assert.True(await messages.MoveNextAsync());
        Assert.Equal(1000, messages.Current.Json.GetProperty("code").GetInt32());
        Assert.False(await messages.MoveNextAsync());
        await server;
    }

    /// <summary>The default transport rejects the same untrusted test certificate.</summary>
    [Fact]
    public async Task DefaultWssTransportRejectsUntrustedCertificate()
    {
        using var certificates = new Certificates();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var uri = Address(listener);
        var server = Serve(listener, certificates.Server, deadline.Token, echo: false);
        using var client = new DesktopWebSocket();
        var rule = DesktopHttpRule.Parse(uri.AbsoluteUri, [], allowed: true, webSocket: true);
        var error = await Assert.ThrowsAsync<WebSocketException>(() => client.Connect("tls", new(uri.AbsoluteUri, [], []),
            [rule], BinaryAssets.MaxInline, deadline.Token));
        Exception? cause = error;
        while (cause is not null && cause is not AuthenticationException) cause = cause.InnerException;
        Assert.NotNull(cause);
        await server;
    }

    /// <summary>A trusted issuer does not bypass hostname validation.</summary>
    [Fact]
    public async Task TrustedWssRejectsCertificateForAnotherHost()
    {
        using var certificates = new Certificates(includeLoopback: false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var uri = Address(listener);
        var server = Serve(listener, certificates.Server, deadline.Token, echo: false);
        using var transport = TrustedTransport(certificates.Root);
        using var client = new DesktopWebSocket(transport);
        var rule = DesktopHttpRule.Parse(uri.AbsoluteUri, [], allowed: true, webSocket: true);
        var error = await Assert.ThrowsAsync<WebSocketException>(() => client.Connect("tls", new(uri.AbsoluteUri, [], []),
            [rule], BinaryAssets.MaxInline, deadline.Token));
        Exception? cause = error;
        while (cause is not null && cause is not AuthenticationException) cause = cause.InnerException;
        Assert.NotNull(cause);
        await server;
    }

    private static HttpMessageInvoker TrustedTransport(X509Certificate2 root)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.Add(root);
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        handler.SslOptions.CertificateChainPolicy = policy;
        return new(handler);
    }

    private static Uri Address(TcpListener listener) =>
        new($"wss://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/socket");

    private static async Task Serve(TcpListener listener, X509Certificate2 certificate, CancellationToken token, bool echo)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        await using var tls = new SslStream(peer.GetStream());
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, token);
            if (!echo) return;
            using var header = new MemoryStream();
            var one = new byte[1];
            uint suffix = 0;
            while (header.Length < 16384)
            {
                if (await tls.ReadAsync(one, token) != 1) throw new IOException("Incomplete WebSocket handshake.");
                header.WriteByte(one[0]);
                suffix = (suffix << 8) | one[0];
                if (suffix == 0x0d0a0d0a) break;
            }
            var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
            var key = lines.Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), token);
            using var socket = WebSocket.CreateFromStream(tls, isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
            var buffer = new byte[256];
            var result = await socket.ReceiveAsync(buffer.AsMemory(), token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            Assert.True(result.EndOfMessage);
            await socket.SendAsync(buffer.AsMemory(0, result.Count), WebSocketMessageType.Text, true, token);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
        }
        catch (Exception ex) when (!echo && ex is (AuthenticationException or IOException)) { }
    }

    private sealed class Certificates : IDisposable
    {
        private readonly ECDsa rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly ECDsa serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        internal X509Certificate2 Root { get; }
        internal X509Certificate2 Server { get; }

        internal Certificates(bool includeLoopback = true)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                var rootRequest = new CertificateRequest("CN=Sharpite Test CA", rootKey, HashAlgorithmName.SHA256);
                rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
                Root = rootRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
                var request = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
                var names = new SubjectAlternativeNameBuilder();
                if (includeLoopback) names.AddIpAddress(IPAddress.Loopback);
                names.AddDnsName("localhost");
                request.CertificateExtensions.Add(names.Build());
                using var issued = request.Create(Root, now.AddMinutes(-5), now.AddHours(12), RandomNumberGenerator.GetBytes(16));
                using var server = issued.CopyWithPrivateKey(serverKey);
                // Schannel uses a temporary user key container. macOS requires
                // a temporary keychain for a private key. Neither installs trust.
                var pfx = server.Export(X509ContentType.Pkcs12);
                var flags = OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet :
                    OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
                try { Server = X509CertificateLoader.LoadPkcs12(pfx, null, flags); }
                finally { CryptographicOperations.ZeroMemory(pfx); }
            }
            catch
            {
                Root?.Dispose();
                serverKey.Dispose();
                rootKey.Dispose();
                throw;
            }
        }

        public void Dispose() { Server.Dispose(); Root.Dispose(); serverKey.Dispose(); rootKey.Dispose(); }
    }
}
