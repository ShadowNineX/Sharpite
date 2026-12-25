using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks desktop authentication registration and grants without interactive prompts.</summary>
public sealed class MacBiometricsTests
{
    /// <summary>Service registration does not expose a generated integration automatically.</summary>
    [Fact]
    public async Task OnlyExplicitlyGrantedStatusChecksReachThePlatform()
    {
        var builder = SharpiteApp.CreateBuilder([]);
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.UseMacBiometrics((BiometricAccess)8));
        builder.UseMacBiometrics(BiometricAccess.Check);
        Assert.DoesNotContain(typeof(IBiometrics), builder.Exports);
        using var app = builder.Build();
        var auth = app.Services.GetRequiredService<IBiometrics>();
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<BiometricDeniedException>(() => auth.CheckStatusAsync(true, token));
        await Assert.ThrowsAsync<BiometricDeniedException>(() => auth.AuthenticateAsync("Check identity", cancellationToken: token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => auth.CheckStatusAsync(false, new CancellationToken(true)));
        if (!OperatingSystem.IsMacOS())
            Assert.Equal(new(false, BiometricKind.None, BiometricStatusCode.Unavailable), await auth.CheckStatusAsync(false, token));
    }
}
