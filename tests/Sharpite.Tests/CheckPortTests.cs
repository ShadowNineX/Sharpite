extern alias SharpiteCli;

using System.Net;
using System.Net.Sockets;
using SharpiteCli::Sharpite.Cli;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies development endpoint parsing and bounded loopback connections.</summary>
public sealed class CheckPortTests
{
    /// <summary>Uses the URI hostname and the explicit port or the appropriate HTTP default.</summary>
    [Theory]
    [InlineData("http://localhost/dev", "localhost", 80)]
    [InlineData("https://localhost/dev?next=http://localhost:42", "localhost", 443)]
    [InlineData("http://127.0.0.1:5173/", "127.0.0.1", 5173)]
    [InlineData("https://[::1]:5173/", "::1", 5173)]
    [InlineData("https://user:password@localhost/dev", "localhost", 443)]
    [InlineData("ftp://localhost:21/", "localhost", 21)]
    public void ReadsExplicitPortsAndHttpDefaults(string url, string expectedHost, int expectedPort)
    {
        Assert.True(CheckPortCommand.TryReadUrl(url, out var host, out var port));
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    /// <summary>Rejects hostless endpoints and protocols without an explicit TCP port.</summary>
    [Theory]
    [InlineData("https://")]
    [InlineData("file:///tmp/site")]
    [InlineData("ftp://localhost/dev")]
    [InlineData("localhost:5173")]
    [InlineData("https://localhost:0/")]
    [InlineData("http://localhost:65536/")]
    public void RejectsInvalidEndpoints(string url) => Assert.False(CheckPortCommand.TryReadUrl(url, out _, out _));

    /// <summary>Distinguishes a listening loopback socket from the same bound port before it listens.</summary>
    [Fact]
    public async Task ConnectsOnlyOnceTheLoopbackSocketListens()
    {
        using var endpoint = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        endpoint.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)endpoint.LocalEndPoint!).Port;
        var token = TestContext.Current.CancellationToken;
        Assert.False(await CheckPortCommand.CanConnectAsync("127.0.0.1", port, token));
        endpoint.Listen(4);
        Assert.True(await CheckPortCommand.CanConnectAsync("127.0.0.1", port, token));
        Assert.True(await CheckPortCommand.CanConnectAsync("localhost", port, token));
    }

    /// <summary>Caller cancellation remains distinguishable from a closed endpoint.</summary>
    [Fact]
    public async Task PropagatesCallerCancellation()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CheckPortCommand.CanConnectAsync("127.0.0.1", 1, new CancellationToken(canceled: true)));
    }
}
