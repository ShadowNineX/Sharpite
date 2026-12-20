using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the shared local authentication policy without accessing an OS prompt.</summary>
public sealed class MobileBiometricsTests
{
    /// <summary>Status and authentication grants are independent.</summary>
    [Fact]
    public async Task CheckingStatusDoesNotAuthorizeAPrompt()
    {
        IBiometrics service = new Probe(BiometricAccess.Check);
        var cancellation = TestContext.Current.CancellationToken;
        Assert.Equal(new(true, BiometricKind.Fingerprint, BiometricStatusCode.Ready),
            await service.CheckStatusAsync(cancellationToken: cancellation));
        await Assert.ThrowsAsync<BiometricDeniedException>(() => service.AuthenticateAsync("Confirm the action", cancellationToken: cancellation));
    }

    /// <summary>A device credential request has to be allowed separately for each operation.</summary>
    [Fact]
    public async Task DeviceCredentialRequiresItsOwnGrant()
    {
        var probe = new Probe(BiometricAccess.Check | BiometricAccess.Authenticate);
        IBiometrics service = probe;
        var cancellation = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<BiometricDeniedException>(() => service.CheckStatusAsync(true, cancellation));
        await Assert.ThrowsAsync<BiometricDeniedException>(() => service.AuthenticateAsync("Confirm the action",
            new() { AllowDeviceCredential = true }, cancellation));
        Assert.Equal(0, probe.Checks);
        Assert.Equal(0, probe.Prompts);
    }

    /// <summary>An outstanding prompt is exclusive and caller cancellation frees its slot.</summary>
    [Fact]
    public async Task CancelingAPromptAllowsANewOne()
    {
        var probe = new Probe(BiometricAccess.All);
        IBiometrics service = probe;
        var cancellation = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var first = service.AuthenticateAsync("Confirm the first action", cancellationToken: cancel.Token);
        await Assert.ThrowsAsync<BiometricBusyException>(() =>
            service.AuthenticateAsync("Confirm another action", cancellationToken: cancellation));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var second = service.AuthenticateAsync("Confirm another action", new() { AllowDeviceCredential = true }, cancellation);
        probe.Authentication.TrySetResult();
        await second;
        Assert.Equal(2, probe.Prompts);
        Assert.True(probe.LastOptions?.AllowDeviceCredential);
    }

    /// <summary>Invalid display text never reaches the system prompt.</summary>
    [Fact]
    public async Task BlankOrOverlongPromptTextIsRejected()
    {
        var probe = new Probe(BiometricAccess.Authenticate);
        IBiometrics service = probe;
        var cancellation = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(() => service.AuthenticateAsync(" ", cancellationToken: cancellation));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AuthenticateAsync("Confirm the action",
            new() { CancelTitle = new string('x', 241) }, cancellation));
        Assert.Equal(0, probe.Prompts);
    }

    private sealed class Probe(BiometricAccess access) : MobileBiometrics(access)
    {
        internal TaskCompletionSource Authentication { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Checks { get; private set; }
        internal int Prompts { get; private set; }
        internal BiometricOptions? LastOptions { get; private set; }

        protected override Task<BiometricStatus> CheckStatusCoreAsync(bool allowDeviceCredential, CancellationToken cancellationToken)
        {
            Checks++;
            return Task.FromResult(new BiometricStatus(true, BiometricKind.Fingerprint, BiometricStatusCode.Ready));
        }

        protected override Task AuthenticateCoreAsync(string reason, BiometricOptions options, CancellationToken cancellationToken)
        {
            Prompts++;
            LastOptions = options;
            Authentication = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return Authentication.Task.WaitAsync(cancellationToken);
        }
    }
}
