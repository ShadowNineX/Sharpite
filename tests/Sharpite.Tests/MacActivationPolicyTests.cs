using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks startup and runtime validation for AppKit activation policy.</summary>
public sealed class MacActivationPolicyTests
{
    /// <summary>Activatable and background policies can be configured without deleting window definitions.</summary>
    [Theory]
    [InlineData(MacActivationPolicy.Regular)]
    [InlineData(MacActivationPolicy.Accessory)]
    [InlineData(MacActivationPolicy.Prohibited)]
    public void StartupPolicyLeavesWindowDefinitionsAvailable(MacActivationPolicy policy)
    {
        var builder = SharpiteApp.CreateBuilder();
        Assert.Null(builder.StartupMacActivationPolicy);
        Assert.Same(builder, builder.UseMacActivationPolicy(policy));
        Assert.Equal(policy, builder.StartupMacActivationPolicy);
        Assert.Contains("main", builder.Definitions.Keys);
    }

    /// <summary>Undefined policies fail without reaching the native adapter.</summary>
    [Fact]
    public void UndefinedPoliciesAreRejectedBeforeNativeDispatch()
    {
        var invalid = (MacActivationPolicy)99;
        var builder = SharpiteApp.CreateBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.UseMacActivationPolicy(invalid));
        using var app = builder.Build();
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = app.SetMacActivationPolicyAsync(invalid); });
    }

    /// <summary>The runtime API reports unavailability outside the macOS system host.</summary>
    [Fact]
    public void RuntimePolicyRequiresMacOS()
    {
        if (OperatingSystem.IsMacOS()) return;
        using var app = SharpiteApp.CreateBuilder().Build();
        Assert.Throws<PlatformNotSupportedException>(() => { _ = app.GetMacActivationPolicyAsync(); });
        Assert.Throws<PlatformNotSupportedException>(() => { _ = app.SetMacActivationPolicyAsync(MacActivationPolicy.Accessory); });
    }
}
