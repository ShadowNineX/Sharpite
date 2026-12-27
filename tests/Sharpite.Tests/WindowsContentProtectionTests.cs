using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks reported capture affinity without opening a native window.</summary>
public sealed class WindowsContentProtectionTests
{
    /// <summary>Decodes both supported protection modes and ignores unknown native values.</summary>
    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, true)]
    [InlineData(0x11u, true)]
    [InlineData(0x10u, null)]
    [InlineData(uint.MaxValue, null)]
    public void ReadbackDistinguishesProtectionAndUnrecognizedAffinity(uint value, bool? expected) =>
        Assert.Equal(expected, WindowsContentProtection.DecodeAffinity(value));
}
