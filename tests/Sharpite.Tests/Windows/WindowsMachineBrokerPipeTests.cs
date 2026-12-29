using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies the local broker rendezvous without sending bytes or launching a second process.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMachineBrokerPipeTests
{
    /// <summary>The caller logon SID gets only data and observation rights; nobody gets instance or ACL rights.</summary>
    [Fact]
    public void DescriptorGrantsExactLogonAndOwnerReadControlOnly()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var caller = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        var logon = new SecurityIdentifier("S-1-5-5-100-200");
        caller = caller with { Token = caller.Token with { LogonSid = logon } };
        var descriptor = new RawSecurityDescriptor(WindowsMachineBrokerPipe.SecurityDescriptorFor(caller));
        Assert.True(descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected));
        Assert.NotNull(descriptor.DiscretionaryAcl);
        Assert.Equal(2, descriptor.DiscretionaryAcl.Count);
        var owner = Assert.IsType<CommonAce>(descriptor.DiscretionaryAcl[0]);
        Assert.Equal("S-1-3-4", owner.SecurityIdentifier.Value);
        Assert.Equal(AceQualifier.AccessAllowed, owner.AceQualifier);
        Assert.Equal(0x00020000, owner.AccessMask);
        var client = Assert.IsType<CommonAce>(descriptor.DiscretionaryAcl[1]);
        Assert.Equal(logon, client.SecurityIdentifier);
        Assert.Equal(AceQualifier.AccessAllowed, client.AceQualifier);
        Assert.Equal(0x00100083, client.AccessMask);

        Assert.Throws<InvalidDataException>(() => WindowsMachineBrokerPipe.SecurityDescriptorFor(
            caller with { Token = caller.Token with { LogonSid = caller.Token.User } }));
        Assert.Throws<InvalidDataException>(() => WindowsMachineBrokerPipe.SecurityDescriptorFor(
            caller with { Token = caller.Token with { LogonSid = null } }));
        Assert.Throws<InvalidDataException>(() => WindowsMachineBrokerPipe.SecurityDescriptorFor(caller with
        {
            Token = caller.Token with { Type = WindowsMachineTokenType.Impersonation, ImpersonationLevel = WindowsMachineImpersonationLevel.Identification }
        }));
    }

    /// <summary>A duplicate rendezvous cannot create another server instance.</summary>
    [Fact]
    public void SecondServerInstanceIsRejected()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var current = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        var operation = Guid.NewGuid();
        using var server = WindowsMachineBrokerPipe.CreateServer(operation, current);
        var duplicate = Assert.Throws<IOException>(() => WindowsMachineBrokerPipe.CreateServer(operation, current).Dispose());
        Assert.Equal(5, Assert.IsType<Win32Exception>(duplicate.InnerException).NativeErrorCode);
    }

    /// <summary>One same-process connection reports the same kernel PID and session at both ends.</summary>
    [Fact(Explicit = true)]
    public async Task SingleLocalRendezvousReportsBothPeersWithoutSendingBytes()
    {
        RequireHostedWindows();
        var current = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        var operation = Guid.NewGuid();
        using var server = WindowsMachineBrokerPipe.CreateServer(operation, current);
        using var client = WindowsMachineBrokerPipe.Connect(operation, current);
        using var timeout = Deadline();
        var expected = new WindowsMachineBrokerPipe.Peer(current.ProcessId, current.Token.SessionId);
        Assert.Equal(expected, client.Server);
        Assert.Equal(expected, await server.WaitForPeerAsync(timeout.Token));
        var extra = Assert.Throws<IOException>(() => WindowsMachineBrokerPipe.Connect(operation, current).Dispose());
        Assert.Equal(231, Assert.IsType<Win32Exception>(extra.InnerException).NativeErrorCode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.WaitForPeerAsync(timeout.Token));
    }

    /// <summary>A same-logon connection is discarded when the expected application PID differs.</summary>
    [Fact(Explicit = true)]
    public async Task DifferentPeerPidNeverReturnsAnAcceptedRendezvous()
    {
        RequireHostedWindows();
        var current = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        var operation = Guid.NewGuid();
        using var server = WindowsMachineBrokerPipe.CreateServer(operation, current with { ProcessId = current.ProcessId + 1 });
        using var client = WindowsMachineBrokerPipe.Connect(operation, current);
        using var timeout = Deadline();
        await Assert.ThrowsAsync<InvalidDataException>(() => server.WaitForPeerAsync(timeout.Token));
        Assert.Throws<IOException>(() => WindowsMachineBrokerPipe.Connect(operation, current).Dispose());
    }

    /// <summary>The client closes a connection whose kernel server PID differs from the expected process.</summary>
    [Fact(Explicit = true)]
    public void DifferentServerPidNeverReturnsAnAcceptedClient()
    {
        RequireHostedWindows();
        var current = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        var operation = Guid.NewGuid();
        using var server = WindowsMachineBrokerPipe.CreateServer(operation, current);
        Assert.Throws<InvalidDataException>(() => WindowsMachineBrokerPipe.Connect(operation,
            current with { ProcessId = current.ProcessId + 1 }).Dispose());
    }

    /// <summary>Canceling an unused rendezvous closes its only server instance.</summary>
    [Fact]
    public async Task CanceledWaitClosesTheRendezvous()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var current = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        var operation = Guid.NewGuid();
        using var server = WindowsMachineBrokerPipe.CreateServer(operation, current);
        using var cancellation = Deadline();
        var wait = server.WaitForPeerAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        using var replacement = WindowsMachineBrokerPipe.CreateServer(operation, current);
    }

    private static void RequireHostedWindows()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("SHARPITE_CI_RUNNER") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "ShadowNineX/Sharpite" ||
            Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") is not ("push" or "workflow_dispatch"))
            Assert.Skip("Connected pipe rendezvous qualification requires a disposable GitHub-hosted Windows runner.");
    }

    private static CancellationTokenSource Deadline()
    {
        var token = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        token.CancelAfter(TimeSpan.FromSeconds(10));
        return token;
    }
}
