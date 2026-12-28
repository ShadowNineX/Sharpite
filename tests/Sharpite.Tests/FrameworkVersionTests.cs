using System.Reflection;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks that framework diagnostics report the installed Sharpite assembly.</summary>
public sealed class FrameworkVersionTests
{
    /// <summary>Reads assembly release metadata independently of the app version and .NET runtime.</summary>
    [Fact]
    public void FrameworkVersionUsesSharpiteAssemblyMetadata()
    {
        using var app = SharpiteApp.CreateBuilder().Identity("org.sharpite.test.version", "Version fixture", "9.8.7-app")
            .Build();
        var informational = typeof(SharpiteApp).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var expected = informational.AsSpan();
        var metadata = expected.IndexOf('+');
        if (metadata >= 0) expected = expected[..metadata];

        Assert.NotEmpty(SharpiteApp.FrameworkVersion);
        Assert.Equal(expected.ToString(), SharpiteApp.FrameworkVersion);
        Assert.Equal("9.8.7-app", app.Info.Version);
        Assert.Equal(Environment.Version.ToString(), app.Info.RuntimeVersion);
    }
}
