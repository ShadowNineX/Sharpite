using System.Runtime.Versioning;
using System.Security.Principal;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies Windows broker endpoint identity without opening an IPC connection or another process.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMachineBrokerPeerIdentityTests
{
    private const string AppImage = @"\\?\Volume{ff231bc0-73a8-4599-a39e-279da05654f7}\Program Files\Test.App\Test.exe";
    private const string BrokerImage = @"\\?\Volume{ff231bc0-73a8-4599-a39e-279da05654f7}\Program Files\Test.App\sharpite-update-broker.exe";

    /// <summary>The native snapshot reads the executing process image and primary token without opening another process.</summary>
    [Fact]
    public void ReadsCurrentProcessAndPrimaryTokenIdentity()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        var first = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        var second = WindowsMachineBrokerPeerIdentity.ReadCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        Assert.Equal(Environment.ProcessId, first.ProcessId);
        Assert.True(first.CreatedFileTime > 0);
        Assert.Equal(WindowsMachineTokenType.Primary, first.Token.Type);
        Assert.Null(first.Token.ImpersonationLevel);
        Assert.Equal(identity.User, first.Token.User);
        Assert.NotEqual(0ul, first.Token.TokenId);
        Assert.True(WindowsProtectedBrokerLease.IsCanonicalVolumePath(first.ImagePath));
        Assert.Equal(Path.GetFileName(Environment.ProcessPath), Path.GetFileName(first.ImagePath), ignoreCase: true);
        Assert.NotEqual(default, first.ImageFile);
        Assert.Equal(first, second);
    }

    /// <summary>The pipe-observed PID and session must identify the retained process, image and primary token.</summary>
    /// <param name="difference">The field to vary from the retained identity.</param>
    [Theory]
    [InlineData("match")]
    [InlineData("pipe-pid")]
    [InlineData("pipe-session")]
    [InlineData("reused-pid")]
    [InlineData("different-process")]
    [InlineData("different-image")]
    [InlineData("same-path-other-file")]
    [InlineData("other-volume")]
    [InlineData("nonphysical-path")]
    [InlineData("changed-session")]
    [InlineData("changed-token")]
    [InlineData("modified-token")]
    public void RejectsMismatchedEndpointEvidence(string difference)
    {
        if (!OperatingSystem.IsWindows()) return;
        var expected = Pair().Application;
        var actual = difference switch
        {
            "match" => expected with { ImagePath = AppImage.ToUpperInvariant() },
            "reused-pid" => expected with { CreatedFileTime = expected.CreatedFileTime + 1 },
            "different-process" => expected with { ProcessId = expected.ProcessId + 1 },
            "different-image" => expected with { ImagePath = BrokerImage },
            "same-path-other-file" => expected with { ImageFile = expected.ImageFile with { IndexHigh = 1 } },
            "other-volume" => expected with { ImageFile = expected.ImageFile with { VolumeSerial = 200 } },
            "nonphysical-path" => expected with { ImagePath = @"C:\Program Files\Test.App\Test.exe" },
            "changed-session" => expected with { Token = expected.Token with { SessionId = 2 } },
            "changed-token" => expected with { Token = expected.Token with { TokenId = 300 } },
            "modified-token" => expected with { Token = expected.Token with { ModifiedId = 400 } },
            _ => expected
        };
        var pid = difference == "pipe-pid" ? expected.ProcessId + 1 : expected.ProcessId;
        var session = difference == "pipe-session" ? 2u : expected.Token.SessionId;
        if (difference == "match") WindowsMachineBrokerPeerIdentity.RequireEndpoint(expected, actual, pid, session);
        else Assert.Throws<InvalidDataException>(() => WindowsMachineBrokerPeerIdentity.RequireEndpoint(expected, actual, pid, session));
    }

    /// <summary>A matching impersonation-token snapshot never authenticates an actual endpoint.</summary>
    [Fact]
    public void IdentificationTokenCannotAuthenticateAnEndpoint()
    {
        if (!OperatingSystem.IsWindows()) return;
        var application = Pair().Application;
        var peer = application with
        {
            Token = application.Token with
            {
                Type = WindowsMachineTokenType.Impersonation,
                ImpersonationLevel = WindowsMachineImpersonationLevel.Identification
            }
        };
        Assert.Throws<InvalidDataException>(() => WindowsMachineBrokerPeerIdentity.RequireEndpoint(
            peer, peer, peer.ProcessId, peer.Token.SessionId));
    }

    /// <summary>Only the same-user medium/full consent pair and reciprocal linked sessions can be approved.</summary>
    /// <param name="difference">The field to vary from the admitted pair.</param>
    [Theory]
    [InlineData("match")]
    [InlineData("identification-app-link")]
    [InlineData("identification-broker-link")]
    [InlineData("other-account")]
    [InlineData("other-session")]
    [InlineData("service-session")]
    [InlineData("same-process")]
    [InlineData("app-elevated")]
    [InlineData("broker-filtered")]
    [InlineData("default-token")]
    [InlineData("linked-app-authentication")]
    [InlineData("linked-broker-authentication")]
    [InlineData("linked-app-logon-sid")]
    [InlineData("linked-broker-logon-sid")]
    [InlineData("linked-account")]
    [InlineData("app-low-integrity")]
    [InlineData("broker-system-integrity")]
    [InlineData("impersonation")]
    [InlineData("primary-with-level")]
    [InlineData("broker-identification")]
    [InlineData("linked-unknown-type")]
    [InlineData("linked-primary-with-level")]
    [InlineData("linked-anonymous")]
    [InlineData("linked-impersonation")]
    [InlineData("linked-delegation")]
    [InlineData("linked-without-level")]
    [InlineData("ui-access")]
    [InlineData("app-container")]
    [InlineData("broker-ui-access")]
    [InlineData("broker-app-container")]
    [InlineData("missing-logon-sid")]
    public void RejectsUnapprovedTokenPairs(string difference)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (application, broker) = Pair();
        var linkedApp = Link(application.Token);
        var linkedBroker = Link(broker.Token);
        var differentUser = new SecurityIdentifier("S-1-5-21-10-20-30-1002");
        var differentLogon = new SecurityIdentifier("S-1-5-5-3-3");
        var app = application.Token;
        var elevated = broker.Token;
        switch (difference)
        {
            case "identification-app-link": linkedApp = ImpersonationLink(linkedApp, WindowsMachineImpersonationLevel.Identification); break;
            case "identification-broker-link": linkedBroker = ImpersonationLink(linkedBroker, WindowsMachineImpersonationLevel.Identification); break;
            case "other-account": elevated = elevated with { User = differentUser }; break;
            case "other-session": elevated = elevated with { SessionId = 2 }; break;
            case "service-session": app = app with { SessionId = 0 }; elevated = elevated with { SessionId = 0 }; break;
            case "same-process": broker = broker with { ProcessId = application.ProcessId }; break;
            case "app-elevated": app = app with { IsElevated = true }; break;
            case "broker-filtered": elevated = elevated with { IsElevated = false }; break;
            case "default-token": elevated = elevated with { Elevation = WindowsMachineTokenElevation.Default }; break;
            case "linked-app-authentication": linkedApp = linkedApp with { AuthenticationId = 999 }; break;
            case "linked-broker-authentication": linkedBroker = linkedBroker with { AuthenticationId = 999 }; break;
            case "linked-app-logon-sid": linkedApp = linkedApp with { LogonSid = differentLogon }; break;
            case "linked-broker-logon-sid": linkedBroker = linkedBroker with { LogonSid = differentLogon }; break;
            case "linked-account": linkedBroker = linkedBroker with { User = differentUser }; break;
            case "app-low-integrity": app = app with { Integrity = 0x1000 }; break;
            case "broker-system-integrity": elevated = elevated with { Integrity = 0x4000 }; break;
            case "impersonation": app = app with { Type = WindowsMachineTokenType.Impersonation, ImpersonationLevel = WindowsMachineImpersonationLevel.Impersonation }; break;
            case "primary-with-level": app = app with { ImpersonationLevel = WindowsMachineImpersonationLevel.Identification }; break;
            case "broker-identification": elevated = elevated with { Type = WindowsMachineTokenType.Impersonation, ImpersonationLevel = WindowsMachineImpersonationLevel.Identification }; break;
            case "linked-unknown-type": linkedApp = linkedApp with { Type = (WindowsMachineTokenType)0 }; break;
            case "linked-primary-with-level": linkedApp = linkedApp with { ImpersonationLevel = WindowsMachineImpersonationLevel.Identification }; break;
            case "linked-anonymous": linkedApp = ImpersonationLink(linkedApp, WindowsMachineImpersonationLevel.Anonymous); break;
            case "linked-impersonation": linkedApp = ImpersonationLink(linkedApp, WindowsMachineImpersonationLevel.Impersonation); break;
            case "linked-delegation": linkedBroker = ImpersonationLink(linkedBroker, WindowsMachineImpersonationLevel.Delegation); break;
            case "linked-without-level": linkedBroker = ImpersonationLink(linkedBroker, null); break;
            case "ui-access": app = app with { UiAccess = true }; break;
            case "app-container": app = app with { IsAppContainer = true }; break;
            case "broker-ui-access": elevated = elevated with { UiAccess = true }; break;
            case "broker-app-container": elevated = elevated with { IsAppContainer = true }; break;
            case "missing-logon-sid": linkedApp = linkedApp with { LogonSid = null }; break;
        }
        application = application with { Token = app };
        broker = broker with { Token = elevated };
        if (difference is "match" or "identification-app-link" or "identification-broker-link")
            WindowsMachineBrokerPeerIdentity.RequireConsentPair(application, broker, linkedApp, linkedBroker);
        else Assert.Throws<InvalidDataException>(() => WindowsMachineBrokerPeerIdentity.RequireConsentPair(
            application, broker, linkedApp, linkedBroker));
    }

    private static WindowsMachineBrokerLinkedLogon Link(WindowsMachineBrokerTokenIdentity token) =>
        new(token.User, token.LogonSid, token.SessionId, token.AuthenticationId, WindowsMachineTokenType.Primary, null);

    private static WindowsMachineBrokerLinkedLogon ImpersonationLink(WindowsMachineBrokerLinkedLogon linked,
        WindowsMachineImpersonationLevel? level) => linked with { Type = WindowsMachineTokenType.Impersonation, ImpersonationLevel = level };

    private static (WindowsMachineBrokerPeerIdentity Application, WindowsMachineBrokerPeerIdentity Broker) Pair()
    {
        var user = new SecurityIdentifier("S-1-5-21-10-20-30-1001");
        var app = new WindowsMachineBrokerTokenIdentity(user, new SecurityIdentifier("S-1-5-5-1-1"), 1, 11, 12, 13,
            WindowsMachineTokenElevation.Limited, false, 0x2000, WindowsMachineTokenType.Primary, null, false, false);
        var broker = new WindowsMachineBrokerTokenIdentity(user, new SecurityIdentifier("S-1-5-5-2-2"), 1, 21, 22, 23,
            WindowsMachineTokenElevation.Full, true, 0x3000, WindowsMachineTokenType.Primary, null, false, false);
        return (new(300, 1000, AppImage, new(100, 1, 0), app), new(301, 1001, BrokerImage, new(100, 2, 0), broker));
    }
}
